using UnityEngine;
using UnityEngine.UI;

[DisallowMultipleComponent]
public class PlayerNameTag : MonoBehaviour
{
    [SerializeField] private Text nameLabel;

    private Camera targetCamera;

    private void Awake()
    {
        if (nameLabel == null)
            nameLabel = GetComponentInChildren<Text>(true);
    }

    public void SetPlayerName(string playerName)
    {
        if (nameLabel == null)
            nameLabel = GetComponentInChildren<Text>(true);

        if (nameLabel != null)
            nameLabel.text = playerName;
    }

    private void LateUpdate()
    {
        if (targetCamera == null || !targetCamera.isActiveAndEnabled)
            targetCamera = Camera.main;

        if (targetCamera == null)
            return;

        Vector3 directionToCamera = targetCamera.transform.position - transform.position;

        if (directionToCamera.sqrMagnitude > 0.0001f)
        {
            transform.rotation = Quaternion.LookRotation(
                directionToCamera.normalized,
                Vector3.up
            );
        }
    }
}
