using UnityEngine;
using UnityEngine.Rendering;

internal sealed class GPUParticle : System.IDisposable
{
    private const int ParticleStride = 48;
    private const int ThreadsPerGroup = 256; // Matches GPUParticle.compute.
    private const int MaxDispatchGroups = 65535;
    private const double DrawCountReadbackInterval = 1.0;
    private const int DrawInstanceCountOffset = sizeof(uint); // Matches DRAW_INSTANCE_COUNT_INDEX in GPUParticle.compute.

    private static readonly int AliveListInId = Shader.PropertyToID("_AliveListIn");
    private static readonly int DepthViewId = Shader.PropertyToID("_ParticleDepthView");
    private static readonly int DepthProjectionId = Shader.PropertyToID("_ParticleDepthProjection");
    private static readonly int DepthViewportSizeId = Shader.PropertyToID("_ParticleDepthViewportSize");
    private static readonly int DepthTilesOutId = Shader.PropertyToID("_DepthTilesOut");
    private static readonly int DepthTilesId = Shader.PropertyToID("_DepthTiles");

    private readonly GPUParticleSystem emitter;
    private int initKernel;
    private int lastSimulationFrame = -1;
    private bool initialized;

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

    private readonly ComputeShader runtimeCompute;
    private Mesh quadMesh;
    private MaterialPropertyBlock properties;

    private readonly int capacity;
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

    internal GPUParticle(GPUParticleSystem emitter)
    {
        this.emitter = emitter;
        capacity = Mathf.Clamp(emitter.maxParticles, 1, MaxDispatchGroups * ThreadsPerGroup);
        nextDrawCountReadbackTime = Time.unscaledTimeAsDouble + DrawCountReadbackInterval;
        runtimeCompute = Object.Instantiate(emitter.computeShader);
        try
        {
            Initialize();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Initialize()
    {
        initKernel = runtimeCompute.FindKernel("Init");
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
    }

    private void BindCullBuffers(int kernel)
    {
        runtimeCompute.SetBuffer(kernel, "_CountersRead", counters);
        runtimeCompute.SetBuffer(kernel, "_DrawArgs", drawArgs);
        runtimeCompute.SetBuffer(kernel, "_ParticleData", particleBuffer);
        runtimeCompute.SetBuffer(kernel, "_VisibleList", visibleList);
    }

    internal void Simulate(CommandBuffer cmd)
    {
        // A camera can be rendered multiple times during a single game frame.
        if (lastSimulationFrame == Time.frameCount)
            return;

        lastSimulationFrame = Time.frameCount;
        if (!initialized)
        {
            cmd.DispatchCompute(runtimeCompute, initKernel, GetThreadGroups(capacity), 1, 1);
            initialized = true;
        }

        float deltaTime = Mathf.Min(Time.deltaTime, 0.05f);
        int aliveCountOutOffset = sizeof(uint) - aliveCountInOffset;
        cmd.SetComputeIntParam(runtimeCompute, "_AliveCountInOffset", aliveCountInOffset);
        cmd.SetComputeIntParam(runtimeCompute, "_AliveCountOutOffset", aliveCountOutOffset);
        cmd.SetComputeFloatParam(runtimeCompute, "_DeltaTime", deltaTime);
        cmd.SetComputeBufferParam(runtimeCompute, simulateKernel, AliveListInId, aliveList);
        cmd.SetComputeBufferParam(runtimeCompute, simulateKernel, "_AliveListOut", nextAliveList);
        cmd.DispatchCompute(runtimeCompute, prepareSimulateKernel, 1, 1, 1);
        cmd.DispatchCompute(runtimeCompute, simulateKernel, dispatchArgs, 0);

        float emission = Mathf.Min(capacity, emissionRemainder + Mathf.Max(0f, emitter.emissionRate) * capacity * deltaTime);
        int emitCount = Mathf.FloorToInt(emission);
        emissionRemainder = emission - emitCount;

        if (emitCount > 0)
        {
            cmd.SetComputeIntParam(runtimeCompute, "_EmitCount", emitCount);
            cmd.SetComputeIntParam(runtimeCompute, "_Frame", frame);
            cmd.SetComputeVectorParam(runtimeCompute, "_EmitterPosition", emitter.transform.position);
            cmd.SetComputeBufferParam(runtimeCompute, emitKernel, "_AliveListOut", nextAliveList);
            cmd.DispatchCompute(runtimeCompute, prepareEmitKernel, 1, 1, 1);
            cmd.DispatchCompute(runtimeCompute, emitKernel, dispatchArgs, 0);
        }

        (aliveList, nextAliveList) = (nextAliveList, aliveList);
        aliveCountInOffset = aliveCountOutOffset;
        frame++;
    }

    internal void BuildDepthTiles(CommandBuffer cmd, GraphicsBuffer depthTiles, Vector4 viewportSize)
    {
        cmd.SetComputeVectorParam(runtimeCompute, DepthViewportSizeId, viewportSize);
        cmd.SetComputeBufferParam(runtimeCompute, buildDepthTilesKernel, DepthTilesOutId, depthTiles);
        cmd.DispatchCompute(runtimeCompute, buildDepthTilesKernel, ((int)viewportSize.z + 7) / 8,
            ((int)viewportSize.w + 7) / 8, 1);
    }

    internal void Cull(CommandBuffer cmd, Vector4[] frustumPlanes, Matrix4x4 view, Matrix4x4 projection,
        Vector4 viewportSize, GraphicsBuffer depthTiles)
    {
        int kernel = depthTiles == null ? cullKernel : depthCullKernel;
        if (depthTiles != null)
        {
            cmd.SetComputeBufferParam(runtimeCompute, kernel, DepthTilesId, depthTiles);
            cmd.SetComputeMatrixParam(runtimeCompute, DepthViewId, view);
            cmd.SetComputeMatrixParam(runtimeCompute, DepthProjectionId, projection);
            cmd.SetComputeVectorParam(runtimeCompute, DepthViewportSizeId, viewportSize);
        }

        cmd.SetComputeIntParam(runtimeCompute, "_AliveCountInOffset", aliveCountInOffset);
        cmd.SetComputeFloatParam(runtimeCompute, "_ParticleSize", emitter.particleMaterial.GetFloat("_Size"));
        cmd.SetComputeVectorArrayParam(runtimeCompute, "_FrustumPlanes", frustumPlanes);
        cmd.SetComputeBufferParam(runtimeCompute, kernel, AliveListInId, aliveList);
        cmd.DispatchCompute(runtimeCompute, prepareCullKernel, 1, 1, 1);
        cmd.DispatchCompute(runtimeCompute, kernel, dispatchArgs, 0);
    }

    internal void Draw(CommandBuffer cmd)
    {
        cmd.DrawMeshInstancedIndirect(quadMesh, 0, emitter.particleMaterial, 0, drawArgs, 0, properties);
        
        /*if (Time.unscaledTimeAsDouble >= nextDrawCountReadbackTime && !drawCountReadbackPending &&
            SystemInfo.supportsAsyncGPUReadback)
            RequestDrawCountReadback(cmd);
            */
    }

    private void RequestDrawCountReadback(CommandBuffer cmd)
    {
        nextDrawCountReadbackTime = Time.unscaledTimeAsDouble + DrawCountReadbackInterval;
        drawCountReadbackPending = true;

        int requestFrame = Time.frameCount;
        GraphicsBuffer source = drawArgs;
        //Debug.Log($"[GPU Particle] drawArgs readback requested: requestFrame={requestFrame}", emitter);
        cmd.RequestAsyncReadback(source, sizeof(uint), DrawInstanceCountOffset, request =>
        {
            int completionFrame = Time.frameCount;
            if (source == drawArgs)
                drawCountReadbackPending = false;
            else
                source.Release();

            if (request.hasError)
            {
                Debug.LogWarning($"[GPU Particle] drawArgs readback failed: requestFrame={requestFrame}, completionFrame={completionFrame}", emitter);
                return;
            }

            uint instanceCount = request.GetData<uint>()[0];
            Debug.Log($"[GPU Particle] drawArgs readback completed: requestFrame={requestFrame}, completionFrame={completionFrame}, instanceCount={instanceCount}", emitter);
        });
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

    public void Dispose()
    {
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
            Object.Destroy(quadMesh);
        if (runtimeCompute)
            Object.Destroy(runtimeCompute);
    }
}
