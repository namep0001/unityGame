
using UnityEngine;
using UnityEngine.UI;
using TMPro;

public class NetworkManagerUI : MonoBehaviour
{
    [Header("Buttons")]
    [SerializeField] private Button hostBtn;
    [SerializeField] private Button clientBtn;
    [SerializeField] private Button disconnectBtn;

    [Header("Client")]
    [SerializeField] private TMP_InputField hostAddressInput;

    [Header("Display")]
    [SerializeField] private TMP_Text statusText;
    [SerializeField] private TMP_Text connectionInfoText;

    [Header("Networking")]
    [SerializeField] private DirectNGOManager directManager;

    private void Awake()
    {
        if (directManager == null)
            directManager = FindObjectOfType<DirectNGOManager>();

        if (directManager == null)
        {
            Debug.LogError("[Multiplayer UI] DirectNGOManager missing!");
            return;
        }

        directManager.StatusChanged += SetStatus;

        hostBtn.onClick.AddListener(CreateHost);
        clientBtn.onClick.AddListener(JoinHost);

        if (disconnectBtn != null)
            disconnectBtn.onClick.AddListener(Disconnect);
    }

    private void OnDestroy()
    {
        if (directManager != null)
            directManager.StatusChanged -= SetStatus;

        if (hostBtn != null)
            hostBtn.onClick.RemoveListener(CreateHost);

        if (clientBtn != null)
            clientBtn.onClick.RemoveListener(JoinHost);

        if (disconnectBtn != null)
            disconnectBtn.onClick.RemoveListener(Disconnect);
    }

    private void CreateHost()
    {
        directManager.StartDirectHost();

        if (connectionInfoText != null)
        {
            connectionInfoText.text =
                "DIRECT HOST\n" +
                "Port: 7777 (UDP)\n\n" +
                "Share your LAN IPv4 address with players.\n" +
                "Find it using CMD: ipconfig";
        }
    }

    private void JoinHost()
    {
        if (hostAddressInput == null)
        {
            SetStatus("Host IP input missing!");
            return;
        }

        directManager.JoinDirect(hostAddressInput.text);
    }

    private void Disconnect()
    {
        directManager.Disconnect();
    }

    private void SetStatus(string message)
    {
        if (statusText != null)
            statusText.text = message;
    }
}
