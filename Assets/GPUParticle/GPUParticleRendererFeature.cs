using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

public sealed class GPUParticleRendererFeature : ScriptableRendererFeature
{
    [Tooltip("Use the camera depth texture to cull fully occluded particles before drawing.")]
    public bool depthCulling = true;

    [Tooltip("Log the CPU frame and latest completed GPU fence each game frame in Play Mode.")]
    public bool logFrameIds = true;

    private ParticlePass pass;
    private readonly Queue<(int frame, GraphicsFence fence)> pending = new();
    private int requestedFrame = -1;
    private int lastSubmittedFrame = -1;
    private int lastCompletedFrame = -1;

    public int CpuFrame => Time.frameCount;

    // CPU frame ID of the latest fence observed as passed, independent of presentation.
    public int GpuCompletedFrame => lastCompletedFrame;

    public int FrameGap => lastCompletedFrame < 0
        ? -1
        : CpuFrame - lastCompletedFrame;

    public override void Create()
    {
        ResetFrameTracking();
        pass?.Dispose();
        pass = new ParticlePass
        {
            renderPassEvent = RenderPassEvent.BeforeRenderingTransparents - 1
        };
    }

    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
    {
        CameraData cameraData = renderingData.cameraData;
        if (Application.isPlaying && cameraData.cameraType == CameraType.Game)
        {
            if (requestedFrame == -1)
            {
                if (SystemInfo.supportsGraphicsFence && SystemInfo.supportsAsyncCompute)
                    RenderPipelineManager.endContextRendering += OnEndContextRendering;
                else
                    Debug.LogWarning("[GPU Particle] Frame tracking requires graphics fences and async compute.", this);
            }
            requestedFrame = CpuFrame;
        }

        foreach (GPUParticleSystem emitter in GPUParticleSystem.ActiveSystems)
        {
            if (!emitter.CanDraw(cameraData.camera))
                continue;

            bool useDepth = depthCulling && SupportsDepthCulling(cameraData);
            pass.ConfigureInput(useDepth ? ScriptableRenderPassInput.Depth : ScriptableRenderPassInput.None);
            renderer.EnqueuePass(pass);
            break;
        }
    }

    private void OnEndContextRendering(ScriptableRenderContext context, List<Camera> cameras)
    {
        // URP has submitted the cameras in this context, including transparent and post-processing passes.
        int frame = CpuFrame;
        if (requestedFrame != frame || lastSubmittedFrame == frame)
            return;

        while (pending.Count > 0 && pending.Peek().fence.passed)
            lastCompletedFrame = pending.Dequeue().frame;

        GraphicsFence fence = Graphics.CreateGraphicsFence(
            GraphicsFenceType.AsyncQueueSynchronisation, SynchronisationStageFlags.AllGPUOperations);
        pending.Enqueue((frame, fence));
        lastSubmittedFrame = frame;

        if (logFrameIds)
        {
            Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, this,
                "[GPU Particle] cpuFrame={0}, gpuCompletedFrame={1}, frameGap={2}",
                frame, GpuCompletedFrame, FrameGap);
        }
    }

    private void ResetFrameTracking()
    {
        RenderPipelineManager.endContextRendering -= OnEndContextRendering;
        pending.Clear();
        requestedFrame = -1;
        lastSubmittedFrame = -1;
        lastCompletedFrame = -1;
    }

    private static bool SupportsDepthCulling(in CameraData cameraData)
    {
        RenderTextureDescriptor target = cameraData.cameraTargetDescriptor;
        return cameraData.renderType == CameraRenderType.Base && !cameraData.camera.stereoEnabled &&
            cameraData.isDefaultViewport && !target.useDynamicScale && target.msaaSamples == 1 &&
            target.dimension == TextureDimension.Tex2D;
    }

    protected override void Dispose(bool disposing)
    {
        ResetFrameTracking();
        pass?.Dispose();
    }

    private sealed class ParticlePass : ScriptableRenderPass
    {
        private readonly Plane[] planes = new Plane[6];
        private readonly Vector4[] frustumPlanes = new Vector4[6];
        private GraphicsBuffer depthTiles;

        public void Dispose()
        {
            depthTiles?.Release();
            depthTiles = null;
        }

        public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
        {
            CameraData cameraData = renderingData.cameraData;
            Matrix4x4 view = cameraData.GetViewMatrix();
            Matrix4x4 projection = cameraData.GetGPUProjectionMatrix();
            GeometryUtility.CalculateFrustumPlanes(cameraData.GetProjectionMatrix() * view, planes);
            for (int i = 0; i < planes.Length; i++)
            {
                Vector3 normal = planes[i].normal;
                frustumPlanes[i] = new Vector4(normal.x, normal.y, normal.z, planes[i].distance);
            }

            CommandBuffer cmd = CommandBufferPool.Get("GPU Particles");
            try
            {
                GraphicsBuffer cameraTiles = null;
                Vector4 viewportSize = default;
                foreach (GPUParticleSystem emitter in GPUParticleSystem.ActiveSystems)
                {
                    if (!emitter.CanDraw(cameraData.camera))
                        continue;

                    GPUParticle particle = emitter.Particle;
                    particle.Simulate(cmd);

                    // All emitters targeting this camera share one depth reduction.
                    if (input == ScriptableRenderPassInput.Depth && cameraTiles == null)
                    {
                        viewportSize = PrepareDepthTiles(cameraData.cameraTargetDescriptor);
                        cameraTiles = depthTiles;
                        particle.BuildDepthTiles(cmd, cameraTiles, viewportSize);
                    }

                    particle.Cull(cmd, frustumPlanes, view, projection, viewportSize, cameraTiles);
                    particle.Draw(cmd);
                }

                context.ExecuteCommandBuffer(cmd);
            }
            finally
            {
                CommandBufferPool.Release(cmd);
            }
        }

        private Vector4 PrepareDepthTiles(RenderTextureDescriptor target)
        {
            int columns = (target.width + 7) / 8;
            int rows = (target.height + 7) / 8;
            if (depthTiles == null || depthTiles.count < columns * rows)
            {
                depthTiles?.Release();
                depthTiles = new GraphicsBuffer(GraphicsBuffer.Target.Structured, columns * rows, sizeof(float));
            }
            return new Vector4(target.width, target.height, columns, rows);
        }
    }
}
