using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

[DefaultExecutionOrder(1000)]
public class GPUParticleSystem : MonoBehaviour
{
    public ComputeShader computeShader;
    public Material particleMaterial;
    public Camera targetCamera;

    [Min(1)]
    public int maxParticles = 100000;

    [Min(0f)]
    [Tooltip("Fraction of the particle pool emitted per second.")]
    public float emissionRate = 0.25f;

    [Tooltip("Cull fully occluded particles when the camera renderer has the GPU Particle Depth Culling feature.")]
    public bool depthOcclusion = true;

    private const int ParticleStride = 48;
    private const int ThreadsPerGroup = 256; // Matches GPUParticle.compute.
    private const int MaxDispatchGroups = 65535;
    private const float MaxParticleLifetime = 3.5f;
    private const float MaxParticleTravel = 12f;
    private const float QuadRadius = 0.70710678f;
    private const double DrawCountReadbackInterval = 1.0;
    private const int DrawInstanceCountOffset = sizeof(uint); // Matches DRAW_INSTANCE_COUNT_INDEX in GPUParticle.compute.

    internal static readonly List<GPUParticleSystem> ActiveSystems = new List<GPUParticleSystem>();
    private static readonly int AliveListInId = Shader.PropertyToID("_AliveListIn");
    private static readonly int DepthViewId = Shader.PropertyToID("_ParticleDepthView");
    private static readonly int DepthProjectionId = Shader.PropertyToID("_ParticleDepthProjection");
    private static readonly int DepthViewportSizeId = Shader.PropertyToID("_ParticleDepthViewportSize");
    private static readonly int DepthTilesOutId = Shader.PropertyToID("_DepthTilesOut");
    private static readonly int DepthTilesId = Shader.PropertyToID("_DepthTiles");

    private readonly Plane[] frustumPlanes = new Plane[6];
    private readonly Vector4[] frustumPlaneVectors = new Vector4[6];

    private GraphicsBuffer particleBuffer;
    private GraphicsBuffer aliveList;
    private GraphicsBuffer nextAliveList;
    private GraphicsBuffer deadList;
    private GraphicsBuffer visibleList;
    private GraphicsBuffer counters;
    private GraphicsBuffer dispatchArgs;
    private GraphicsBuffer drawArgs;
    private double nextDrawCountReadbackTime;
    private bool drawCountReadbackPending;

    private ComputeShader runtimeCompute;
    private Mesh quadMesh;
    private MaterialPropertyBlock properties;

    private int capacity;
    private int frame;
    private float emissionRemainder;
    private int aliveCountInOffset;
    private int prepareSimulateKernel;
    private int prepareEmitKernel;
    private int prepareCullKernel;
    private int emitKernel;
    private int simulateKernel;
    private int cullKernel;
    private int buildDepthTilesKernel;
    private int depthCullKernel;

    private Bounds emissionBounds;
    private Bounds previousEmissionBounds;
    private float emissionWindowAge;

    internal Camera DrawCamera { get; private set; }

    private void OnEnable()
    {
        if (!computeShader || !particleMaterial ||
            !SystemInfo.supportsComputeShaders ||
            !SystemInfo.supportsInstancing ||
            !SystemInfo.supportsIndirectArgumentsBuffer)
        {
            Debug.LogError("GPU Particle initialization failed.", this);
            enabled = false;
            return;
        }

        capacity = Mathf.Clamp(maxParticles, 1, MaxDispatchGroups * ThreadsPerGroup);
        frame = 0;
        aliveCountInOffset = 0;
        emissionRemainder = 0f;
        emissionWindowAge = 0f;
        emissionBounds = previousEmissionBounds = new Bounds(transform.position, Vector3.zero);
        nextDrawCountReadbackTime = Time.unscaledTimeAsDouble + DrawCountReadbackInterval;

        runtimeCompute = Instantiate(computeShader);
        int initKernel = runtimeCompute.FindKernel("Init");
        prepareSimulateKernel = runtimeCompute.FindKernel("PrepareSimulate");
        prepareEmitKernel = runtimeCompute.FindKernel("PrepareEmit");
        prepareCullKernel = runtimeCompute.FindKernel("PrepareCull");
        emitKernel = runtimeCompute.FindKernel("Emit");
        simulateKernel = runtimeCompute.FindKernel("Simulate");
        cullKernel = runtimeCompute.FindKernel("Cull");
        buildDepthTilesKernel = runtimeCompute.FindKernel("BuildDepthTiles");
        depthCullKernel = runtimeCompute.FindKernel("CullWithDepth");

        particleBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, ParticleStride);
        aliveList = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, sizeof(uint));
        nextAliveList = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, sizeof(uint));
        deadList = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, sizeof(uint));
        visibleList = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, sizeof(uint));
        // The compute shader stores both Alive counts, the Dead count, and the current emit count.
        counters = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 4, sizeof(uint));
        dispatchArgs = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, 3, sizeof(uint));

        quadMesh = CreateQuad();
        drawArgs = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, 1, GraphicsBuffer.IndirectDrawIndexedArgs.size);
        drawArgs.SetData(new[]
        {
            new GraphicsBuffer.IndirectDrawIndexedArgs
            {
                indexCountPerInstance = quadMesh.GetIndexCount(0),
                startIndex = quadMesh.GetIndexStart(0),
                baseVertexIndex = quadMesh.GetBaseVertex(0)
            }
        });

        runtimeCompute.SetInt("_MaxParticles", capacity);
        runtimeCompute.SetBuffer(initKernel, "_DeadListOut", deadList);
        runtimeCompute.SetBuffer(initKernel, "_Counters", counters);
        runtimeCompute.Dispatch(initKernel, GetThreadGroups(capacity), 1, 1);

        runtimeCompute.SetBuffer(prepareSimulateKernel, "_Counters", counters);
        runtimeCompute.SetBuffer(prepareSimulateKernel, "_DispatchArgs", dispatchArgs);
        runtimeCompute.SetBuffer(prepareEmitKernel, "_Counters", counters);
        runtimeCompute.SetBuffer(prepareEmitKernel, "_DispatchArgs", dispatchArgs);
        runtimeCompute.SetBuffer(prepareCullKernel, "_CountersRead", counters);
        runtimeCompute.SetBuffer(prepareCullKernel, "_DispatchArgs", dispatchArgs);
        runtimeCompute.SetBuffer(prepareCullKernel, "_DrawArgs", drawArgs);
        runtimeCompute.SetBuffer(simulateKernel, "_Counters", counters);
        runtimeCompute.SetBuffer(simulateKernel, "_Particles", particleBuffer);
        runtimeCompute.SetBuffer(simulateKernel, "_DeadListOut", deadList);
        runtimeCompute.SetBuffer(emitKernel, "_CountersRead", counters);
        runtimeCompute.SetBuffer(emitKernel, "_Particles", particleBuffer);
        runtimeCompute.SetBuffer(emitKernel, "_DeadListIn", deadList);
        BindCullBuffers(cullKernel);
        BindCullBuffers(depthCullKernel);

        properties = new MaterialPropertyBlock();
        properties.SetBuffer("_Particles", particleBuffer);
        properties.SetBuffer("_VisibleList", visibleList);

        ActiveSystems.Add(this);
        RenderPipelineManager.endCameraRendering += OnEndCameraRendering;
    }

    private void LateUpdate()
    {
        DrawCamera = null;
        if (particleBuffer == null)
            return;

        float deltaTime = Mathf.Min(Time.deltaTime, 0.05f);
        Vector3 emitterPosition = transform.position;
        Simulate(deltaTime, emitterPosition);
        UpdateEmissionBounds(deltaTime, emitterPosition);

        Camera camera = targetCamera ? targetCamera : Camera.main;
        if (!camera || !camera.isActiveAndEnabled || (camera.cullingMask & (1 << gameObject.layer)) == 0)
            return;

        DrawCamera = camera;
        CullAndDraw(camera);
        if (GraphicsSettings.currentRenderPipeline == null)
            RequestDrawCountReadback();
    }

    private void BindCullBuffers(int kernel)
    {
        runtimeCompute.SetBuffer(kernel, "_CountersRead", counters);
        runtimeCompute.SetBuffer(kernel, "_DrawArgs", drawArgs);
        runtimeCompute.SetBuffer(kernel, "_ParticleData", particleBuffer);
        runtimeCompute.SetBuffer(kernel, "_VisibleList", visibleList);
    }

    private void Simulate(float deltaTime, Vector3 emitterPosition)
    {
        int aliveCountOutOffset = sizeof(uint) - aliveCountInOffset;
        runtimeCompute.SetInt("_AliveCountInOffset", aliveCountInOffset);
        runtimeCompute.SetInt("_AliveCountOutOffset", aliveCountOutOffset);
        runtimeCompute.SetFloat("_DeltaTime", deltaTime);
        runtimeCompute.SetBuffer(simulateKernel, AliveListInId, aliveList);
        runtimeCompute.SetBuffer(simulateKernel, "_AliveListOut", nextAliveList);
        runtimeCompute.Dispatch(prepareSimulateKernel, 1, 1, 1);
        runtimeCompute.DispatchIndirect(simulateKernel, dispatchArgs);

        float emission = Mathf.Min(capacity, emissionRemainder + Mathf.Max(0f, emissionRate) * capacity * deltaTime);
        int emitCount = Mathf.FloorToInt(emission);
        emissionRemainder = emission - emitCount;

        if (emitCount > 0)
        {
            runtimeCompute.SetInt("_EmitCount", emitCount);
            runtimeCompute.SetInt("_Frame", frame);
            runtimeCompute.SetVector("_EmitterPosition", emitterPosition);
            runtimeCompute.SetBuffer(emitKernel, "_AliveListOut", nextAliveList);
            runtimeCompute.Dispatch(prepareEmitKernel, 1, 1, 1);
            runtimeCompute.DispatchIndirect(emitKernel, dispatchArgs);

            //Debug.Log($"[Frame {frame}] Emitted {emitCount} particles. emission count: {emission}. emission remainder: {emissionRemainder}");
        }

        (aliveList, nextAliveList) = (nextAliveList, aliveList);
        aliveCountInOffset = aliveCountOutOffset;
        frame++;
    }

    private void CullAndDraw(Camera camera)
    {
        GeometryUtility.CalculateFrustumPlanes(camera, frustumPlanes);
        for (int i = 0; i < frustumPlanes.Length; i++)
        {
            Plane plane = frustumPlanes[i];
            Vector3 normal = plane.normal;
            frustumPlaneVectors[i] = new Vector4(normal.x, normal.y, normal.z, plane.distance);
        }

        float particleSize = particleMaterial.GetFloat("_Size");
        runtimeCompute.SetInt("_AliveCountInOffset", aliveCountInOffset);
        runtimeCompute.SetFloat("_ParticleSize", particleSize);
        runtimeCompute.SetVectorArray("_FrustumPlanes", frustumPlaneVectors);
        runtimeCompute.SetBuffer(cullKernel, AliveListInId, aliveList);
        runtimeCompute.Dispatch(prepareCullKernel, 1, 1, 1);
        runtimeCompute.DispatchIndirect(cullKernel, dispatchArgs);

        Bounds drawBounds = emissionBounds;
        drawBounds.Encapsulate(previousEmissionBounds);
        drawBounds.Expand(2f * (MaxParticleTravel + Mathf.Abs(particleSize) * QuadRadius));

        var renderParams = new RenderParams(particleMaterial)
        {
            camera = camera,
            layer = gameObject.layer,
            matProps = properties,
            worldBounds = drawBounds,
            shadowCastingMode = ShadowCastingMode.Off,
            receiveShadows = false
        };
        Graphics.RenderMeshIndirect(renderParams, quadMesh, drawArgs);
    }

    internal void BuildDepthTiles(CommandBuffer cmd, GraphicsBuffer depthTiles, Vector4 viewportSize)
    {
        cmd.SetComputeVectorParam(runtimeCompute, DepthViewportSizeId, viewportSize);
        cmd.SetComputeBufferParam(runtimeCompute, buildDepthTilesKernel, DepthTilesOutId, depthTiles);
        cmd.DispatchCompute(runtimeCompute, buildDepthTilesKernel, ((int)viewportSize.z + 7) / 8,
            ((int)viewportSize.w + 7) / 8, 1);
    }

    internal void CullWithDepth(CommandBuffer cmd, Matrix4x4 view, Matrix4x4 projection,
        Vector4 viewportSize, GraphicsBuffer depthTiles)
    {
        cmd.SetComputeBufferParam(runtimeCompute, depthCullKernel, DepthTilesId, depthTiles);
        cmd.SetComputeMatrixParam(runtimeCompute, DepthViewId, view);
        cmd.SetComputeMatrixParam(runtimeCompute, DepthProjectionId, projection);
        cmd.SetComputeVectorParam(runtimeCompute, DepthViewportSizeId, viewportSize);
        cmd.SetComputeBufferParam(runtimeCompute, depthCullKernel, AliveListInId, aliveList);

        // Replace the frustum-only results before URP executes the queued indirect draw.
        cmd.DispatchCompute(runtimeCompute, prepareCullKernel, 1, 1, 1);
        cmd.DispatchCompute(runtimeCompute, depthCullKernel, dispatchArgs, 0);
    }

    private void OnEndCameraRendering(ScriptableRenderContext context, Camera camera)
    {
        if (camera == DrawCamera)
            RequestDrawCountReadback();
    }

    private void RequestDrawCountReadback()
    {
        double now = Time.unscaledTimeAsDouble;
        if (now < nextDrawCountReadbackTime || drawCountReadbackPending || !SystemInfo.supportsAsyncGPUReadback)
            return;

        nextDrawCountReadbackTime = now + DrawCountReadbackInterval;
        drawCountReadbackPending = true;

        int requestFrame = Time.frameCount;
        GraphicsBuffer source = drawArgs;
        Debug.Log($"[GPU Particle] drawArgs readback requested: requestFrame={requestFrame}", this);
        AsyncGPUReadback.Request(source, sizeof(uint), DrawInstanceCountOffset, request =>
        {
            int completionFrame = Time.frameCount;
            if (source == drawArgs)
                drawCountReadbackPending = false;
            else
                source.Release();

            if (request.hasError)
            {
                Debug.LogWarning($"[GPU Particle] drawArgs readback failed: requestFrame={requestFrame}, completionFrame={completionFrame}", this);
                return;
            }

            uint instanceCount = request.GetData<uint>()[0];
            Debug.Log($"[GPU Particle] drawArgs readback completed: requestFrame={requestFrame}, completionFrame={completionFrame}, instanceCount={instanceCount}", this);
        });
    }

    private void UpdateEmissionBounds(float deltaTime, Vector3 emitterPosition)
    {
        // Keep recent spawn positions in the draw bounds even when the emitter moves.
        emissionWindowAge += deltaTime;
        if (emissionWindowAge >= MaxParticleLifetime)
        {
            previousEmissionBounds = emissionBounds;
            emissionBounds = new Bounds(emitterPosition, Vector3.zero);
            emissionWindowAge -= MaxParticleLifetime;
        }

        emissionBounds.Encapsulate(emitterPosition);
    }

    private static int GetThreadGroups(int count)
    {
        return (count + ThreadsPerGroup - 1) / ThreadsPerGroup;
    }

    private static Mesh CreateQuad()
    {
        var mesh = new Mesh { name = "GPU Particle Quad" };
        mesh.vertices = new[]
        {
            new Vector3(-0.5f, -0.5f, 0),
            new Vector3( 0.5f, -0.5f, 0),
            new Vector3( 0.5f,  0.5f, 0),
            new Vector3(-0.5f,  0.5f, 0)
        };
        mesh.uv = new[]
        {
            new Vector2(0, 0),
            new Vector2(1, 0),
            new Vector2(1, 1),
            new Vector2(0, 1)
        };
        mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
        mesh.RecalculateBounds();
        return mesh;
    }

    private void OnDisable()
    {
        RenderPipelineManager.endCameraRendering -= OnEndCameraRendering;
        ActiveSystems.Remove(this);
        DrawCamera = null;

        particleBuffer?.Release();
        particleBuffer = null;
        aliveList?.Release();
        nextAliveList?.Release();
        deadList?.Release();
        visibleList?.Release();
        counters?.Release();
        dispatchArgs?.Release();
        // A pending readback releases its source in the callback after the component is disabled.
        if (!drawCountReadbackPending)
            drawArgs?.Release();
        drawArgs = null;
        drawCountReadbackPending = false;

        if (quadMesh)
            Destroy(quadMesh);
        if (runtimeCompute)
            Destroy(runtimeCompute);
    }
}
