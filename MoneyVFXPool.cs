using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Small local-only ParticleSystem pool. No particle state is sent over the network.
/// Each client plays the same cosmetic effect at the replicated event position.
/// </summary>
[DisallowMultipleComponent]
public sealed class MoneyVFXPool : MonoBehaviour
{
    [SerializeField] private ParticleSystem particlePrefab;
    [SerializeField, Min(0)] private int prewarmCount = 8;
    [SerializeField] private float particleScale = 1f;

    private readonly Stack<ParticleSystem> available = new Stack<ParticleSystem>();
    private readonly List<ParticleSystem> active = new List<ParticleSystem>();
    private Material runtimeParticleMaterial;

    private void Awake()
    {
        for (int i = 0; i < prewarmCount; i++)
            available.Push(CreateParticleSystem());
    }

    public void PlaySpawn(Vector3 position)
    {
        Play(position, new Color(0.42f, 1f, 0.62f, 1f), 1.25f, 18, 1.2f);
    }

    public void PlayPickup(Vector3 position, byte denominationIndex)
    {
        Color color = denominationIndex >= 3
            ? new Color(1f, 0.84f, 0.34f, 1f)
            : new Color(0.58f, 1f, 0.68f, 1f);

        int count = denominationIndex >= 4 ? 24 : denominationIndex >= 2 ? 18 : 12;
        float scale = denominationIndex >= 3 ? 1.25f : 1f;
        Play(position + Vector3.up * 0.12f, color, scale, count, 1.5f);
    }

    public void PlayLanding(Vector3 position)
    {
        Play(position, new Color(0.65f, 1f, 0.72f, 1f), 0.45f, 5, 0.45f);
    }

    public void PlayScatter(Vector3 position)
    {
        Play(position, new Color(0.7f, 1f, 0.7f, 1f), 0.7f, 7, 0.8f);
    }

    private void Play(
        Vector3 position,
        Color color,
        float scale,
        int particleCount,
        float speed)
    {
        ParticleSystem system = available.Count > 0
            ? available.Pop()
            : CreateParticleSystem();

        system.gameObject.SetActive(true);
        system.transform.position = position;
        system.transform.rotation = Quaternion.identity;
        system.transform.localScale = Vector3.one * particleScale * scale;

        ParticleSystem.MainModule main = system.main;
        main.startColor = color;
        main.startSpeed = new ParticleSystem.MinMaxCurve(speed * 0.45f, speed);
        main.startSize = new ParticleSystem.MinMaxCurve(0.025f * scale, 0.075f * scale);
        main.startLifetime = new ParticleSystem.MinMaxCurve(0.28f, 0.7f);

        ParticleSystem.EmissionModule emission = system.emission;
        emission.rateOverTime = 0f;
        emission.SetBursts(new[]
        {
            new ParticleSystem.Burst(0f, (short)Mathf.Clamp(particleCount, 1, 64))
        });

        system.Clear(true);
        system.Play(true);
        active.Add(system);
    }

    private ParticleSystem CreateParticleSystem()
    {
        GameObject effectObject = new GameObject("MoneyFX_Pooled");
        effectObject.transform.SetParent(transform, false);

        ParticleSystem system;
        if (particlePrefab != null)
        {
            Destroy(effectObject);
            system = Instantiate(particlePrefab, transform);
            system.name = "MoneyFX_Pooled";
        }
        else
        {
            system = effectObject.AddComponent<ParticleSystem>();
            ConfigureDefaultParticleSystem(system);
        }

        system.gameObject.SetActive(true);
        system.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
        system.gameObject.SetActive(false);
        return system;
    }

    private void ConfigureDefaultParticleSystem(ParticleSystem system)
    {
        ParticleSystem.MainModule main = system.main;
        main.duration = 0.8f;
        main.loop = false;
        main.playOnAwake = false;
        main.startLifetime = new ParticleSystem.MinMaxCurve(0.28f, 0.7f);
        main.startSpeed = new ParticleSystem.MinMaxCurve(0.45f, 1.5f);
        main.startSize = new ParticleSystem.MinMaxCurve(0.025f, 0.075f);
        main.startColor = new Color(0.6f, 1f, 0.7f, 1f);
        main.gravityModifier = 0.35f;
        main.maxParticles = 64;
        main.simulationSpace = ParticleSystemSimulationSpace.World;

        ParticleSystem.EmissionModule emission = system.emission;
        emission.rateOverTime = 0f;
        emission.SetBursts(new[]
        {
            new ParticleSystem.Burst(0f, (short)14)
        });

        ParticleSystem.ShapeModule shape = system.shape;
        shape.enabled = true;
        shape.shapeType = ParticleSystemShapeType.Sphere;
        shape.radius = 0.09f;
        shape.radiusThickness = 0.35f;

        ParticleSystemRenderer particleRenderer = system.GetComponent<ParticleSystemRenderer>();
        particleRenderer.renderMode = ParticleSystemRenderMode.Billboard;

        if (runtimeParticleMaterial == null)
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Particles/Unlit");
            if (shader == null)
                shader = Shader.Find("Particles/Standard Unlit");
            if (shader == null)
                shader = Shader.Find("Sprites/Default");

            if (shader != null)
                runtimeParticleMaterial = new Material(shader);
        }

        if (runtimeParticleMaterial != null)
            particleRenderer.sharedMaterial = runtimeParticleMaterial;
    }

    private void Update()
    {
        for (int i = active.Count - 1; i >= 0; i--)
        {
            ParticleSystem system = active[i];
            if (system != null && system.IsAlive(true))
                continue;

            if (system != null)
            {
                system.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                system.gameObject.SetActive(false);
                available.Push(system);
            }

            active.RemoveAt(i);
        }
    }

    private void OnDestroy()
    {
        if (runtimeParticleMaterial != null)
            Destroy(runtimeParticleMaterial);
    }
}
