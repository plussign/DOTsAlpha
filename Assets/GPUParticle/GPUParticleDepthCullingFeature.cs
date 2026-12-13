using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

public sealed class GPUParticleDepthCullingFeature : ScriptableRendererFeature
{
    private DepthCullingPass pass;

    public override void Create()
    {
        pass?.Dispose();
        pass = new DepthCullingPass
        {
            renderPassEvent = RenderPassEvent.BeforeRenderingTransparents - 1
        };
    }

    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
    {
        CameraData cameraData = renderingData.cameraData;
        RenderTextureDescriptor target = cameraData.cameraTargetDescriptor;
        if (cameraData.renderType != CameraRenderType.Base || cameraData.camera.stereoEnabled ||
            !cameraData.isDefaultViewport || target.useDynamicScale || target.msaaSamples != 1 ||
            target.dimension != TextureDimension.Tex2D)
            return;

        foreach (GPUParticleSystem system in GPUParticleSystem.ActiveSystems)
        {
            if (!system.depthOcclusion || system.DrawCamera != cameraData.camera)
                continue;

            pass.ConfigureInput(ScriptableRenderPassInput.Depth);
            renderer.EnqueuePass(pass);
            break;
        }
    }

    protected override void Dispose(bool disposing)
    {
        pass?.Dispose();
    }

    private sealed class DepthCullingPass : ScriptableRenderPass
    {
        private GraphicsBuffer depthTiles;

        public void Dispose()
        {
            depthTiles?.Release();
            depthTiles = null;
        }

        public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
        {
            CameraData cameraData = renderingData.cameraData;
            RenderTextureDescriptor target = cameraData.cameraTargetDescriptor;
            // One farthest depth per 8x8 tile, shared by all emitters for this camera.
            int columns = (target.width + 7) / 8;
            int rows = (target.height + 7) / 8;
            Vector4 viewportSize = new Vector4(target.width, target.height, columns, rows);
            if (depthTiles == null || depthTiles.count < columns * rows)
            {
                depthTiles?.Release();
                depthTiles = new GraphicsBuffer(GraphicsBuffer.Target.Structured, columns * rows, sizeof(float));
            }
            Matrix4x4 view = cameraData.GetViewMatrix();
            Matrix4x4 projection = cameraData.GetGPUProjectionMatrix();

            CommandBuffer cmd = CommandBufferPool.Get("GPU Particle Depth Culling");
            try
            {
                bool tilesReady = false;
                foreach (GPUParticleSystem system in GPUParticleSystem.ActiveSystems)
                {
                    if (!system.depthOcclusion || system.DrawCamera != cameraData.camera)
                        continue;

                    if (!tilesReady)
                    {
                        system.BuildDepthTiles(cmd, depthTiles, viewportSize);
                        tilesReady = true;
                    }

                    system.CullWithDepth(cmd, view, projection, viewportSize, depthTiles);
                }

                context.ExecuteCommandBuffer(cmd);
            }
            finally
            {
                CommandBufferPool.Release(cmd);
            }
        }
    }
}
