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

    private const int ParticleStride = 48;
    private const int ThreadsPerGroup = 256; // Matches GPUParticle.compute.
    private const int MaxDispatchGroups = 65535;
    private const float MaxParticleLifetime = 3.5f;
    private const float MaxParticleTravel = 12f;
    private const float QuadRadius = 0.70710678f;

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

    private Bounds emissionBounds;
    private Bounds previousEmissionBounds;
    private float emissionWindowAge;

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

        runtimeCompute = Instantiate(computeShader);
        int initKernel = runtimeCompute.FindKernel("Init");
        prepareSimulateKernel = runtimeCompute.FindKernel("PrepareSimulate");
        prepareEmitKernel = runtimeCompute.FindKernel("PrepareEmit");
        prepareCullKernel = runtimeCompute.FindKernel("PrepareCull");
        emitKernel = runtimeCompute.FindKernel("Emit");
        simulateKernel = runtimeCompute.FindKernel("Simulate");
        cullKernel = runtimeCompute.FindKernel("Cull");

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
        runtimeCompute.SetBuffer(cullKernel, "_CountersRead", counters);
        runtimeCompute.SetBuffer(cullKernel, "_DrawArgs", drawArgs);
        runtimeCompute.SetBuffer(cullKernel, "_ParticleData", particleBuffer);
        runtimeCompute.SetBuffer(cullKernel, "_VisibleList", visibleList);

        properties = new MaterialPropertyBlock();
        properties.SetBuffer("_Particles", particleBuffer);
        properties.SetBuffer("_VisibleList", visibleList);
    }

    private void LateUpdate()
    {
        if (particleBuffer == null)
            return;

        float deltaTime = Mathf.Min(Time.deltaTime, 0.05f);
        Vector3 emitterPosition = transform.position;
        Simulate(deltaTime, emitterPosition);
        UpdateEmissionBounds(deltaTime, emitterPosition);

        Camera camera = targetCamera ? targetCamera : Camera.main;
        if (camera && camera.isActiveAndEnabled && (camera.cullingMask & (1 << gameObject.layer)) != 0)
            CullAndDraw(camera);
    }

    private void Simulate(float deltaTime, Vector3 emitterPosition)
    {
        int aliveCountOutOffset = sizeof(uint) - aliveCountInOffset;
        runtimeCompute.SetInt("_AliveCountInOffset", aliveCountInOffset);
        runtimeCompute.SetInt("_AliveCountOutOffset", aliveCountOutOffset);
        runtimeCompute.SetFloat("_DeltaTime", deltaTime);
        runtimeCompute.SetBuffer(simulateKernel, "_AliveListIn", aliveList);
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
        runtimeCompute.SetBuffer(cullKernel, "_AliveListIn", aliveList);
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
        particleBuffer?.Release();
        particleBuffer = null;
        aliveList?.Release();
        nextAliveList?.Release();
        deadList?.Release();
        visibleList?.Release();
        counters?.Release();
        dispatchArgs?.Release();
        drawArgs?.Release();

        if (quadMesh)
            Destroy(quadMesh);
        if (runtimeCompute)
            Destroy(runtimeCompute);
    }
}
