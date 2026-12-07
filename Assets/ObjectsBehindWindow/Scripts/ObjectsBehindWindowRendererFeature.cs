using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.Universal.Internal;

public class ObjectsBehindWindowRendererFeature : ScriptableRendererFeature
{
    [SerializeField] private RenderTexture targetTexture;
    [SerializeField] private string sourceSceneName;

    private DrawObjectsPass opaquePass;
    private DrawObjectsPass transparentPass;
    private RTHandle targetHandle;
    private int sceneLayerMask;

    public override void Create()
    {
        sceneLayerMask = LayerMask.GetMask("Scene02");
        // Both passes must finish before the main opaque pass draws the window.
        opaquePass = new DrawObjectsPass(
            "Scene02 Opaques", true, RenderPassEvent.AfterRenderingPrePasses,
            RenderQueueRange.opaque, sceneLayerMask, StencilState.defaultValue, 0);
        transparentPass = new DrawObjectsPass(
            "Scene02 Transparents", false, RenderPassEvent.AfterRenderingPrePasses + 1,
            RenderQueueRange.transparent, sceneLayerMask, StencilState.defaultValue, 0);
    }

    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
    {
        CameraData cameraData = renderingData.cameraData;
        Camera camera = cameraData.camera;
        if (targetTexture == null || sceneLayerMask == 0 ||
            cameraData.cameraType != CameraType.Game || cameraData.renderType != CameraRenderType.Base ||
            camera.targetTexture != null || !camera.CompareTag("MainCamera") ||
            (!string.IsNullOrEmpty(sourceSceneName) && camera.gameObject.scene.name != sourceSceneName))
        {
            return;
        }

        var targetId = new RenderTargetIdentifier(targetTexture);
        if (targetHandle == null || targetHandle.nameID != targetId)
        {
            targetHandle?.Release();
            // Wrap the identifier so releasing the handle leaves the RT asset intact.
            targetHandle = RTHandles.Alloc(targetId, targetTexture.name);
        }

        RenderBufferStoreAction colorStore = targetTexture.antiAliasing > 1
            ? RenderBufferStoreAction.StoreAndResolve
            : RenderBufferStoreAction.Store;

        opaquePass.ConfigureTarget(targetHandle, targetHandle);
        opaquePass.ConfigureClear(ClearFlag.All, CoreUtils.ConvertSRGBToActiveColorSpace(camera.backgroundColor));
        opaquePass.ConfigureColorStoreAction(colorStore);

        transparentPass.ConfigureTarget(targetHandle, targetHandle);
        transparentPass.ConfigureColorStoreAction(colorStore);

        renderer.EnqueuePass(opaquePass);
        renderer.EnqueuePass(transparentPass);
    }

    protected override void Dispose(bool disposing)
    {
        targetHandle?.Release();
        targetHandle = null;
    }
}
