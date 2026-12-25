using TMPro;
using UnityEngine;
using UnityEngine.UI;

[DisallowMultipleComponent]
public class PlayerNameTag : MonoBehaviour
{
    [Header("Text")]
    [SerializeField] private TMP_Text tmpLabel;
    [SerializeField] private Text nameLabel;
    [SerializeField] private TextMesh worldText;

    [Header("Billboard")]
    [Tooltip("Enable this if the text is visible but appears mirrored or faces backwards.")]
    [SerializeField] private bool flipFacing = true;

    private Camera targetCamera;
    private bool warnedAboutMissingText;

    private void Awake()
    {
        FindTextComponents();
    }

    private void FindTextComponents()
    {
        // TMP_Text supports both TextMeshPro (3D) and TextMeshProUGUI (Canvas).
        if (tmpLabel == null)
            tmpLabel = GetComponentInChildren<TMP_Text>(true);

        // Keep support for the older Unity UI Text and 3D TextMesh components.
        if (nameLabel == null)
            nameLabel = GetComponentInChildren<Text>(true);

        if (worldText == null)
            worldText = GetComponentInChildren<TextMesh>(true);
    }

    public void SetPlayerName(string playerName)
    {
        FindTextComponents();

        if (tmpLabel != null)
            tmpLabel.text = playerName;

        if (nameLabel != null)
            nameLabel.text = playerName;

        if (worldText != null)
            worldText.text = playerName;

        if (tmpLabel == null && nameLabel == null && worldText == null &&
            !warnedAboutMissingText)
        {
            warnedAboutMissingText = true;
            Debug.LogWarning(
                "[PlayerNameTag] No TextMeshPro, UI Text, or 3D TextMesh was found. " +
                "Add a text component as a child or assign it in the Inspector.",
                this
            );
        }
    }

    public void SetVisible(bool visible)
    {
        FindTextComponents();

        if (tmpLabel != null)
            tmpLabel.enabled = visible;

        if (nameLabel != null)
            nameLabel.enabled = visible;

        if (worldText != null)
            worldText.GetComponent<Renderer>().enabled = visible;
    }

    private void LateUpdate()
    {
        // Each client uses its own local camera, so every remote name tag
        // faces the viewer on that particular computer.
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