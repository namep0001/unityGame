using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Local-only representation of a replicated dollar bill.
/// Position, rotation and bending are derived from Host-supplied state and ServerTime.
/// It contains no NetworkObject, Rigidbody or Collider.
/// </summary>
[DisallowMultipleComponent]
public sealed class MoneyBillVisual : MonoBehaviour
{
    private Transform modelRoot;
    private MeshFilter meshFilter;
    private MeshRenderer meshRenderer;
    private Mesh deformedMesh;
    private Vector3[] baseVertices;
    private Vector3[] deformedVertices;
    private Bounds originalBounds;
    private MoneyBillNetworkData data;
    private bool initialized;
    private bool hasReportedLanding;
    private bool hasRenderedAirborneFrame;
    private float nextDeformTime;
    private float bendStrength = 0.026f;
    private float flutterStrength = 1f;
    private float driftStrength = 0.22f;
    private float scatterArcHeight = 0.65f;
    private float groundLift = 0.012f;

    public uint BillId => data.id;
    public Vector3 GroundPosition => data.endPosition;
    public bool IsGrounded(double serverTime)
    {
        return serverTime >= data.startServerTime + Mathf.Max(0.01f, data.duration);
    }

    /// <summary>Instantiates the supplied FBX model once for this pooled visual.</summary>
    public bool Initialize(GameObject modelPrefab, Material material)
    {
        if (initialized)
        {
            SetMaterial(material);
            return true;
        }

        if (modelPrefab == null)
            return false;

        modelRoot = Instantiate(modelPrefab, transform, false).transform;
        modelRoot.localPosition = Vector3.zero;
        modelRoot.localRotation = Quaternion.identity;

        meshFilter = modelRoot.GetComponentInChildren<MeshFilter>(true);
        if (meshFilter == null || meshFilter.sharedMesh == null)
        {
            Debug.LogError("[MoneyBillVisual] The curved bill model has no MeshFilter with a mesh.", modelRoot);
            Destroy(modelRoot.gameObject);
            modelRoot = null;
            return false;
        }

        meshRenderer = meshFilter.GetComponent<MeshRenderer>();
        if (meshRenderer == null)
            meshRenderer = modelRoot.GetComponentInChildren<MeshRenderer>(true);

        deformedMesh = Instantiate(meshFilter.sharedMesh);
        deformedMesh.name = meshFilter.sharedMesh.name + " (Runtime Bill Mesh)";
        deformedMesh.MarkDynamic();
        meshFilter.sharedMesh = deformedMesh;

        baseVertices = deformedMesh.vertices;
        deformedVertices = new Vector3[baseVertices.Length];
        originalBounds = deformedMesh.bounds;

        if (meshRenderer != null)
        {
            meshRenderer.shadowCastingMode = ShadowCastingMode.Off;
            meshRenderer.receiveShadows = false;
            SetMaterial(material);
        }

        initialized = true;
        return true;
    }

    public void SetMaterial(Material material)
    {
        if (meshRenderer == null || material == null)
            return;

        int subMeshCount = meshFilter != null && meshFilter.sharedMesh != null
            ? Mathf.Max(1, meshFilter.sharedMesh.subMeshCount)
            : 1;

        Material[] materials = new Material[subMeshCount];
        for (int i = 0; i < materials.Length; i++)
            materials[i] = material;

        meshRenderer.sharedMaterials = materials;
    }

    public void SetData(MoneyBillNetworkData newData)
    {
        bool motionChanged = !data.Equals(newData);
        data = newData;

        if (motionChanged)
        {
            hasReportedLanding = false;
            hasRenderedAirborneFrame = false;
            nextDeformTime = 0f;

            // Pooled visuals may have been used for a previously bent bill.
            // Restore the source geometry before this bill starts animating.
            if (deformedMesh != null && baseVertices != null)
            {
                deformedMesh.vertices = baseVertices;
                deformedMesh.RecalculateNormals();
                deformedMesh.bounds = originalBounds;
            }
        }
    }

    /// <summary>Returns true exactly once when this bill finishes a fall/scatter flight.</summary>
    public bool Render(double serverTime)
    {
        if (!initialized)
            return false;

        double elapsed = serverTime - data.startServerTime;
        float duration = Mathf.Max(0.01f, data.duration);
        float t = Mathf.Clamp01((float)(elapsed / duration));
        float eased = t * t * (3f - 2f * t);
        float phase = (data.seed & 0x00FFFFFFu) / 16777215f * Mathf.PI * 2f;

        if (t >= 1f)
        {
            transform.position = data.endPosition + Vector3.up * groundLift;
            transform.rotation = Quaternion.Euler(0f, data.endYaw, 0f);

            if (hasRenderedAirborneFrame && !hasReportedLanding)
            {
                hasReportedLanding = true;
                Deform(1f, (float)serverTime, phase);
                return true;
            }

            hasReportedLanding = true;
            return false;
        }

        hasReportedLanding = false;
        hasRenderedAirborneFrame = true;
        Vector3 position = Vector3.LerpUnclamped(data.startPosition, data.endPosition, eased);
        float fade = 1f - t;

        if (data.isScatterFlight)
        {
            position.y += Mathf.Sin(t * Mathf.PI) * scatterArcHeight;
            float drift = Mathf.Sin(t * 8f + phase) * 0.08f * fade;
            position.x += drift;
        }
        else
        {
            float driftX = Mathf.Sin(t * 11f + phase) * driftStrength * fade;
            float driftZ = Mathf.Sin(t * 7.3f + phase * 1.7f) * driftStrength * 0.55f * fade;
            float bob = Mathf.Sin(t * 23f + phase) * 0.055f * fade;
            position.x += driftX;
            position.z += driftZ;
            position.y += bob;
        }

        transform.position = position + Vector3.up * groundLift;

        float yaw = Mathf.LerpAngle(data.startYaw, data.endYaw, eased);
        float pitch;
        float roll;

        if (data.isScatterFlight)
        {
            pitch = Mathf.Sin(t * Mathf.PI) * 48f * flutterStrength;
            roll = Mathf.Cos(t * Mathf.PI) * 35f * flutterStrength;
            yaw += t * 280f;
        }
        else
        {
            pitch = Mathf.Sin(t * 17f + phase) * 54f * fade * flutterStrength;
            roll = Mathf.Cos(t * 13f + phase * 1.3f) * 58f * fade * flutterStrength;
            yaw += Mathf.Sin(t * 9f + phase) * 28f * fade;
        }

        transform.rotation = Quaternion.Euler(pitch, yaw, roll);

        if (Time.unscaledTime >= nextDeformTime)
        {
            nextDeformTime = Time.unscaledTime + 0.04f; // 25 Hz CPU deformation while moving.
            Deform(t, (float)serverTime, phase);
        }

        return false;
    }

    private void Deform(float normalizedTime, float time, float phase)
    {
        if (deformedMesh == null || baseVertices == null || baseVertices.Length == 0)
            return;

        float halfWidth = Mathf.Max(originalBounds.extents.x, originalBounds.extents.z, 0.0001f);
        float amplitude = halfWidth * bendStrength * (0.25f + 0.75f * (1f - normalizedTime));
        float waveTime = time * 8f;

        for (int i = 0; i < baseVertices.Length; i++)
        {
            Vector3 vertex = baseVertices[i];
            float nx = (vertex.x - originalBounds.center.x) / Mathf.Max(originalBounds.extents.x, 0.0001f);
            float nz = (vertex.z - originalBounds.center.z) / Mathf.Max(originalBounds.extents.z, 0.0001f);

            float edge = nx * nx * 0.65f + nz * nz * 0.35f;
            float wave = Mathf.Sin(nx * 3.4f + phase + waveTime) *
                         (1f - Mathf.Abs(nz) * 0.28f);

            vertex.y += wave * amplitude + edge * amplitude * 0.32f;
            vertex.z += Mathf.Sin(nx * 2.2f + phase * 0.7f + waveTime * 0.65f) *
                        amplitude * 0.16f;

            deformedVertices[i] = vertex;
        }

        deformedMesh.vertices = deformedVertices;
        deformedMesh.RecalculateNormals();
        Bounds expanded = originalBounds;
        expanded.Expand(halfWidth * bendStrength * 2f);
        deformedMesh.bounds = expanded;
    }

    public void SetGroundLift(float value)
    {
        groundLift = Mathf.Max(0f, value);
    }

    public void SetAnimationSettings(float bend, float flutter, float drift, float scatterArc)
    {
        bendStrength = Mathf.Clamp(bend, 0f, 0.1f);
        flutterStrength = Mathf.Clamp(flutter, 0f, 2f);
        driftStrength = Mathf.Clamp(drift, 0f, 1f);
        scatterArcHeight = Mathf.Clamp(scatterArc, 0.05f, 3f);
    }

    private void OnDestroy()
    {
        if (deformedMesh != null)
            Destroy(deformedMesh);
    }
}
