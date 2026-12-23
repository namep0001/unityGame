using UnityEngine;
using UnityEngine.UI;

[DisallowMultipleComponent]
public class PlayerNameTag : MonoBehaviour
{
    [Header("Text")]
    [SerializeField] private Text nameLabel;
    [SerializeField] private TextMesh worldText;

    [Header("Billboard")]
    [Tooltip("Enable this if the text is visible but appears mirrored or faces backwards.")]
    [SerializeField] private bool flipFacing = true;

    private Camera targetCamera;
    private Renderer worldTextRenderer;
    private bool warnedAboutMissingText;

    private void Awake()
    {
        FindTextComponents();
    }

    private void FindTextComponents()
    {
        if (nameLabel == null)
            nameLabel = GetComponentInChildren<Text>(true);

        if (worldText == null)
            worldText = GetComponentInChildren<TextMesh>(true);

        if (worldText != null && worldTextRenderer == null)
            worldTextRenderer = worldText.GetComponent<Renderer>();
    }

    public void SetPlayerName(string playerName)
    {
        FindTextComponents();

        if (nameLabel != null)
            nameLabel.text = playerName;

        if (worldText != null)
            worldText.text = playerName;

        if (nameLabel == null && worldText == null && !warnedAboutMissingText)
        {
            warnedAboutMissingText = true;
            Debug.LogWarning(
                "[PlayerNameTag] No Unity UI Text or 3D TextMesh was found. " +
                "Add a Text component as a child or assign it in the Inspector.",
                this
            );
        }
    }

    public void SetVisible(bool visible)
    {
        FindTextComponents();

        if (nameLabel != null)
            nameLabel.enabled = visible;

        if (worldTextRenderer != null)
            worldTextRenderer.enabled = visible;
    }

    private void LateUpdate()
    {
        // This is the local camera on this machine. Each client therefore
        // turns every remote player's label toward its own viewpoint.
        targetCamera = PlayerNetwork.LocalPlayerCamera;

        // Fallback for testing before the local network player has spawned.
        if (targetCamera == null || !targetCamera.isActiveAndEnabled)
            targetCamera = Camera.main;

        if (targetCamera == null)
            return;

        Vector3 directionToCamera = targetCamera.transform.position - transform.position;

        if (directionToCamera.sqrMagnitude < 0.0001f)
            return;

        Quaternion billboardRotation = Quaternion.LookRotation(
            directionToCamera.normalized,
            Vector3.up
        );

        if (flipFacing)
            billboardRotation *= Quaternion.Euler(0f, 180f, 0f);

        transform.rotation = billboardRotation;
    }
}
