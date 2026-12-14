using System.Collections.Generic;
using UnityEngine;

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

    internal static readonly List<GPUParticleSystem> ActiveSystems = new List<GPUParticleSystem>();
    internal GPUParticle Particle { get; private set; }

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

        Particle = new GPUParticle(this);
        ActiveSystems.Add(this);
    }

    internal bool CanDraw(Camera camera)
    {
        Camera selectedCamera = targetCamera ? targetCamera : Camera.main;
        return camera == selectedCamera && particleMaterial && (camera.cullingMask & (1 << gameObject.layer)) != 0;
    }

    private void OnDisable()
    {
        ActiveSystems.Remove(this);
        Particle?.Dispose();
        Particle = null;
    }
}
