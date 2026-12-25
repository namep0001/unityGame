using System;
using System.Threading.Tasks;

using UnityEngine;
using UnityEngine.UI;
using TMPro;

public class NetworkManagerUI : MonoBehaviour
{
    [Header("DIRECT PLAY - HOST")]
    [SerializeField] private Button directHostBtn;
    [SerializeField] private TMP_Text directHostIPText;
    [SerializeField] private TMP_Text directHostPortText;

    [Header("DIRECT PLAY - CLIENT")]
    [SerializeField] private TMP_InputField directIPInput;
    [SerializeField] private TMP_InputField directPortInput;
    [SerializeField] private Button directJoinBtn;

    [Header("RELAY PLAY - HOST")]
    [SerializeField] private Button relayCreateBtn;
    [SerializeField] private TMP_Text relayCodeDisplay;

    [Header("RELAY PLAY - CLIENT")]
    [SerializeField] private TMP_InputField relayJoinCodeInput;
    [SerializeField] private Button relayJoinBtn;

    [Header("GENERAL")]
    [SerializeField] private Button disconnectBtn;
    [SerializeField] private TMP_Text statusText;

    [Header("NETWORK MANAGERS")]
    [SerializeField] private DirectNGOManager directManager;
    [SerializeField] private RelayNGOManager relayManager;

    private void Awake()
    {
        if (directManager == null)
            directManager = FindObjectOfType<DirectNGOManager>();

        if (relayManager == null)
            relayManager = FindObjectOfType<RelayNGOManager>();

        if (directManager == null)
            Debug.LogError("[Multiplayer UI] DirectNGOManager missing!", this);

        if (relayManager == null)
            Debug.LogError("[Multiplayer UI] RelayNGOManager missing!", this);

        if (directManager != null)
            directManager.StatusChanged += SetStatus;

        if (relayManager != null)
            relayManager.StatusChanged += SetStatus;

        if (directHostBtn != null)
            directHostBtn.onClick.AddListener(CreateDirectHost);

        if (directJoinBtn != null)
            directJoinBtn.onClick.AddListener(JoinDirectHost);

        if (relayCreateBtn != null)
            relayCreateBtn.onClick.AddListener(CreateRelayGame);

        if (relayJoinBtn != null)
            relayJoinBtn.onClick.AddListener(JoinRelayGame);

        if (disconnectBtn != null)
            disconnectBtn.onClick.AddListener(Disconnect);

        InitializeInputDefaults();
        RefreshDirectHostInfo();

        if (relayCodeDisplay != null)
            relayCodeDisplay.text = "Join Code: Not created";

        SetStatus("Ready. Choose Direct Play or Relay Play.");
    }

    private void OnDestroy()
    {
        if (directManager != null)
            directManager.StatusChanged -= SetStatus;

        if (relayManager != null)
            relayManager.StatusChanged -= SetStatus;

        if (directHostBtn != null)
            directHostBtn.onClick.RemoveListener(CreateDirectHost);

        if (directJoinBtn != null)
            directJoinBtn.onClick.RemoveListener(JoinDirectHost);

        if (relayCreateBtn != null)
            relayCreateBtn.onClick.RemoveListener(CreateRelayGame);

        if (relayJoinBtn != null)
            relayJoinBtn.onClick.RemoveListener(JoinRelayGame);

        if (disconnectBtn != null)
            disconnectBtn.onClick.RemoveListener(Disconnect);
    }

    private void InitializeInputDefaults()
    {
        if (directPortInput != null &&
            string.IsNullOrWhiteSpace(directPortInput.text))
        {
            int defaultPort = directManager != null ? directManager.Port : 7777;
            directPortInput.text = defaultPort.ToString();
        }
    }

    // DIRECT PLAY: HOST
    private async void CreateDirectHost()
    {
        if (directManager == null)
        {
            SetStatus("DirectNGOManager is not assigned.");
            return;
        }

        if (directHostBtn != null)
            directHostBtn.interactable = false;

        if (directHostIPText != null)
            directHostIPText.text = "Detecting LAN IP, public IP and router forwarding...";

        SetStatus("Preparing Direct Internet hosting...");

        try
        {
            bool started = await directManager.StartDirectHostAsync();

            RefreshDirectHostInfo();

            if (!started)
                SetStatus("Direct host could not start. Check the Console.");
        }
        catch (Exception ex)
        {
            SetStatus("Direct host setup failed: " + ex.Message);
            Debug.LogException(ex);
            RefreshDirectHostInfo();
        }
        finally
        {
            if (directHostBtn != null)
                directHostBtn.interactable = true;
        }
    }

    // Display both the LAN address and the Internet endpoint for the host.
    private void RefreshDirectHostInfo()
    {
        if (directManager == null)
            return;

        string lanIP = directManager.GetLocalIPv4Address();
        string publicIP = directManager.PublicIPv4Address;

        if (directHostIPText != null)
        {
            string lanLine =
                string.IsNullOrEmpty(lanIP) || lanIP == "127.0.0.1"
                    ? "LAN IP: Not detected"
                    : "LAN IP: " + lanIP;

            string publicLine =
                string.IsNullOrEmpty(publicIP)
                    ? "Internet IP: Not detected"
                    : "Internet IP: " + publicIP;

            string mappingLine = directManager.IsUpnpMapped
                ? "Router forwarding: UPnP mapping created"
                : "Router forwarding: Not confirmed; manual UDP forwarding may be required";

            directHostIPText.text =
                lanLine + "\n" +
                publicLine + "\n" +
                mappingLine + "\n" +
                directManager.InternetSetupStatus;
        }

        if (directHostPortText != null)
        {
            directHostPortText.text =
                "Port: " + directManager.PublicPort + " (UDP)";
        }

        if (directPortInput != null &&
            string.IsNullOrWhiteSpace(directPortInput.text))
        {
            directPortInput.text = directManager.PublicPort.ToString();
        }
    }

    // DIRECT PLAY: CLIENT
    private void JoinDirectHost()
    {
        if (directManager == null)
        {
            SetStatus("DirectNGOManager is not assigned.");
            return;
        }

        if (directIPInput == null)
        {
            SetStatus("Direct IP input field is not assigned.");
            return;
        }

        string hostIP = directIPInput.text.Trim();

        if (string.IsNullOrWhiteSpace(hostIP))
        {
            SetStatus("Enter the host IP address.");
            return;
        }

        int remotePort = directManager.Port;

        if (directPortInput != null &&
            !string.IsNullOrWhiteSpace(directPortInput.text) &&
            !int.TryParse(directPortInput.text.Trim(), out remotePort))
        {
            SetStatus("Port must be a valid number.");
            return;
        }

        if (remotePort < 1 || remotePort > 65535)
        {
            SetStatus("Port must be between 1 and 65535.");
            return;
        }

        directManager.JoinDirect(hostIP, remotePort);
    }

    // RELAY PLAY: HOST
    private async void CreateRelayGame()
    {
        if (relayManager == null)
        {
            SetStatus("RelayNGOManager is not assigned.");
            return;
        }

        SetRelayButtonsInteractable(false);

        if (relayCodeDisplay != null)
            relayCodeDisplay.text = "Join Code: Creating...";

        try
        {
            bool success = await relayManager.CreateGameAsync();

            if (success)
            {
                if (relayCodeDisplay != null)
                    relayCodeDisplay.text = "Join Code: " + relayManager.CurrentJoinCode;
            }
            else if (relayCodeDisplay != null)
            {
                relayCodeDisplay.text = "Join Code: Creation failed";
            }
        }
        catch (Exception ex)
        {
            SetStatus("Relay creation error: " + ex.Message);
            Debug.LogException(ex);

            if (relayCodeDisplay != null)
                relayCodeDisplay.text = "Join Code: Creation failed";
        }
        finally
        {
            SetRelayButtonsInteractable(true);
        }
    }

    // RELAY PLAY: CLIENT
    private async void JoinRelayGame()
    {
        if (relayManager == null)
        {
            SetStatus("RelayNGOManager is not assigned.");
            return;
        }

        if (relayJoinCodeInput == null)
        {
            SetStatus("Relay Join Code input field is not assigned.");
            return;
        }

        string joinCode = relayJoinCodeInput.text.Trim();

        if (string.IsNullOrWhiteSpace(joinCode))
        {
            SetStatus("Enter a Relay Join Code.");
            return;
        }

        SetRelayButtonsInteractable(false);

        try
        {
            await relayManager.JoinGameAsync(joinCode);
        }
        catch (Exception ex)
        {
            SetStatus("Relay join error: " + ex.Message);
            Debug.LogException(ex);
        }
        finally
        {
            SetRelayButtonsInteractable(true);
        }
    }

    private void SetRelayButtonsInteractable(bool interactable)
    {
        if (relayCreateBtn != null)
            relayCreateBtn.interactable = interactable;

        if (relayJoinBtn != null)
            relayJoinBtn.interactable = interactable;
    }

    // DISCONNECT
    private void Disconnect()
    {
        // Only the manager that owns the active session will shut down NGO.
        if (directManager != null)
            directManager.Disconnect();

        if (relayManager != null)
            relayManager.Disconnect();
    }

    // STATUS
    private void SetStatus(string message)
    {
        Debug.Log("[Multiplayer UI] " + message);

        if (statusText != null)
            statusText.text = message;
    }
}
