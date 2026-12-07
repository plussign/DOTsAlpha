using UnityEngine;
using UnityEngine.Rendering;

public class GPUParticleSystem : MonoBehaviour
{
    public ComputeShader computeShader;
    public Material particleMaterial;

    [Min(1)]
    public int maxParticles = 100000;

    private GraphicsBuffer particleBuffer;
    private GraphicsBuffer aliveListBuffer;
    private GraphicsBuffer argsBuffer;

    private Mesh quadMesh;
    private Material runtimeMaterial;
    private MaterialPropertyBlock properties;

    private int initKernel;
    private int simulateKernel;
    private int capacity;
    private int threadGroups;

    private int frame;
    private Vector3 emitterPosition;

    private const int ParticleStride = 48;

    private RenderParams rp;

    void OnEnable()
    {
        if (!computeShader || !particleMaterial ||
            !SystemInfo.supportsComputeShaders ||
            !SystemInfo.supportsInstancing ||
            !SystemInfo.supportsIndirectArgumentsBuffer)
        {
            Debug.LogError("GPU Particle initialization failed.");
            enabled = false;
            return;
        }

        emitterPosition = transform.position;
        capacity = Mathf.Max(1, maxParticles);

        // 创建 Quad Mesh
        quadMesh = CreateQuad();

        runtimeMaterial = new Material(particleMaterial);
        //runtimeMaterial.enableInstancing = true;
        
        // 粒子数据 Buffer
        particleBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, ParticleStride); /*new ComputeBuffer(
            capacity,
            ParticleStride,
            ComputeBufferType.Structured
        );*/

        // 存活粒子索引 Buffer
        aliveListBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Append, capacity, sizeof(uint)); /*new ComputeBuffer(
            capacity,
            sizeof(uint),
            ComputeBufferType.Append
        );*/

        // Indirect Draw 参数 Buffer
        argsBuffer = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, 1, GraphicsBuffer.IndirectDrawIndexedArgs.size);

        /*uint[] args = new uint[5]
        {
            quadMesh.GetIndexCount(0),
            0,
            quadMesh.GetIndexStart(0),
            quadMesh.GetBaseVertex(0),
            0
        };*/

        var args = new GraphicsBuffer.IndirectDrawIndexedArgs
        {
            indexCountPerInstance = quadMesh.GetIndexCount(0),
            instanceCount = 0,
            startIndex = quadMesh.GetIndexStart(0),
            baseVertexIndex = quadMesh.GetBaseVertex(0),
            startInstance = 0
        };
        argsBuffer.SetData(new[] {args});

        initKernel = computeShader.FindKernel("Init");

        simulateKernel = computeShader.FindKernel(
            "Simulate"
        );

        computeShader.GetKernelThreadGroupSizes(
            simulateKernel,
            out uint threadX,
            out _,
            out _
        );

        threadGroups = Mathf.CeilToInt(
            capacity / (float)threadX
        );

        // 初始化全部粒子
        computeShader.SetInt("_MaxParticles", capacity);

        computeShader.SetVector(
            "_EmitterPosition",
            emitterPosition
        );

        computeShader.SetBuffer(
            initKernel,
            "_Particles",
            particleBuffer
        );

        computeShader.Dispatch(
            initKernel, threadGroups, 1, 1
        );

        properties = new MaterialPropertyBlock();

        properties.SetBuffer(
            "_Particles", particleBuffer
        );

        properties.SetBuffer(
            "_AliveList", aliveListBuffer
        );

        rp = new RenderParams(runtimeMaterial)
        {
            layer = gameObject.layer,
            //camera = camera,
            matProps = properties,
            shadowCastingMode = ShadowCastingMode.Off,
            receiveShadows = false,
        };


        frame = 0;
    }

    void Update()
    {
        if (particleBuffer == null)
            return;

        capacity = Mathf.Max(1, maxParticles);
        emitterPosition = transform.position;

        // 1. 清空 Alive List 的计数器
        aliveListBuffer.SetCounterValue(0);

        // 2. 更新 Compute Shader 参数
        computeShader.SetInt("_MaxParticles", capacity);
        computeShader.SetInt("_Frame", frame++);

        computeShader.SetFloat(
            "_DeltaTime",
            Mathf.Min(Time.deltaTime, 0.05f)
        );

        computeShader.SetVector(
            "_EmitterPosition",
            emitterPosition
        );

        computeShader.SetBuffer(
            simulateKernel,
            "_Particles",
            particleBuffer
        );

        computeShader.SetBuffer(
            simulateKernel,
            "_AliveList",
            aliveListBuffer
        );

        // 3. GPU 粒子模拟
        computeShader.Dispatch(
            simulateKernel,
            threadGroups,
            1,
            1
        );

        // 4. 将 Alive Counter 复制到 Instance Count
        GraphicsBuffer.CopyCount(
            aliveListBuffer,
            argsBuffer,
            sizeof(uint)
        );

        // 5. 绘制全部存活粒子
        Bounds bounds = new Bounds(
            emitterPosition,
            Vector3.one * 40.0f
        );
/*
        Graphics.DrawMeshInstancedIndirect(
            quadMesh,
            0,
            runtimeMaterial,
            bounds,
            argsBuffer,
            0,
            properties,
            ShadowCastingMode.Off,
            false,
            gameObject.layer,
            null,
            LightProbeUsage.Off
        );*/

        rp.worldBounds = bounds;
        Graphics.RenderMeshIndirect(rp, quadMesh, argsBuffer);
    }

    private Mesh CreateQuad()
    {
        Mesh mesh = new Mesh();

        mesh.name = "GPU Particle Quad";

        mesh.vertices = new Vector3[]
        {
            new Vector3(-0.5f, -0.5f, 0),
            new Vector3( 0.5f, -0.5f, 0),
            new Vector3( 0.5f,  0.5f, 0),
            new Vector3(-0.5f,  0.5f, 0)
        };

        mesh.uv = new Vector2[]
        {
            new Vector2(0, 0),
            new Vector2(1, 0),
            new Vector2(1, 1),
            new Vector2(0, 1)
        };

        mesh.triangles = new int[]
        {
            0, 1, 2,
            0, 2, 3
        };

        mesh.RecalculateBounds();

        return mesh;
    }

    void OnDisable()
    {
        particleBuffer?.Release();
        aliveListBuffer?.Release();
        argsBuffer?.Release();

        particleBuffer = null;
        aliveListBuffer = null;
        argsBuffer = null;

        if (quadMesh)
            Destroy(quadMesh);

        if (runtimeMaterial)
            Destroy(runtimeMaterial);
    }
}