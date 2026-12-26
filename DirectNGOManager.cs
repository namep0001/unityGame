using System;
using System.Collections;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Tasks;

using UnityEngine;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;

public class DirectNGOManager : MonoBehaviour
{
    [Header("Network")]
    [SerializeField] private NetworkManager networkManager;
    [SerializeField] private int port = 7777;

    [Header("Player Limit")]
    [Range(2, 4)]
    [SerializeField] private int maxPlayers = 4;

    [Header("Connection")]
    [SerializeField] private float connectionTimeout = 25f;

    public int Port => port;
    public int PublicPort { get; private set; }
    public string LocalIPv4Address { get; private set; }
    public string PublicIPv4Address { get; private set; }
    public string InternetSetupStatus { get; private set; }
    public bool IsUpnpMapped { get; private set; }

    public event Action<string> StatusChanged;

    private UnityTransport transport;
    private Coroutine connectionRoutine;
    private bool isDirectSession;
    private bool isPreparingHost;

    private string upnpControlUrl;
    private string upnpServiceType;

    private void Awake()
    {
        if (networkManager == null)
            networkManager = NetworkManager.Singleton;

        if (networkManager == null)
            networkManager = FindObjectOfType<NetworkManager>();

        if (networkManager == null)
        {
            Debug.LogError("[Direct] NetworkManager not found!", this);
            return;
        }

        transport = networkManager.GetComponent<UnityTransport>();

        if (transport == null)
        {
            Debug.LogError("[Direct] UnityTransport not found!", this);
            return;
        }

        networkManager.NetworkConfig.ConnectionApproval = true;
        networkManager.OnClientConnectedCallback += OnClientConnected;
        networkManager.OnClientDisconnectCallback += OnClientDisconnected;

        PublicPort = port;
        RefreshLocalIP();
    }

    private void OnDestroy()
    {
        if (networkManager != null)
        {
            networkManager.OnClientConnectedCallback -= OnClientConnected;
            networkManager.OnClientDisconnectCallback -= OnClientDisconnected;
        }

        if (IsUpnpMapped)
            _ = RemoveUpnpMappingAsync();
    }

    private void OnApplicationQuit()
    {
        if (!IsUpnpMapped)
            return;

        try
        {
            // Best-effort cleanup before the process exits.
            DirectInternetHelper.TryDeletePortMappingAsync(
                upnpControlUrl,
                upnpServiceType,
                PublicPort
            ).GetAwaiter().GetResult();

            IsUpnpMapped = false;
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[Direct] UPnP cleanup failed: " + ex.Message);
        }
    }

    // Returns the active computer's private IPv4 address for LAN hosting.
    public string GetLocalIPv4Address()
    {
        RefreshLocalIP();
        return LocalIPv4Address;
    }

    private void RefreshLocalIP()
    {
        LocalIPv4Address = FindLocalIPv4Address();

        if (string.IsNullOrEmpty(LocalIPv4Address))
            LocalIPv4Address = "127.0.0.1";
    }

    private string FindLocalIPv4Address()
    {
        try
        {
            NetworkInterface[] interfaces =
                NetworkInterface.GetAllNetworkInterfaces();

            // Prefer Ethernet, then Wi-Fi, then another active adapter.
            for (int priority = 0; priority < 3; priority++)
            {
                foreach (NetworkInterface nic in interfaces)
                {
                    if (nic.OperationalStatus != OperationalStatus.Up)
                        continue;

                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
                        IsVirtualOrVPNAdapter(nic))
                    {
                        continue;
                    }

                    int adapterPriority =
                        nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 0 :
                        nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 1 : 2;

                    if (adapterPriority != priority)
                        continue;

                    foreach (UnicastIPAddressInformation info
                        in nic.GetIPProperties().UnicastAddresses)
                    {
                        IPAddress address = info.Address;

                        if (address.AddressFamily != AddressFamily.InterNetwork)
                            continue;

                        if (IPAddress.IsLoopback(address))
                            continue;

                        if (IsPrivateIPv4(address))
                            return address.ToString();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[Direct] LAN IP detection failed: " + ex.Message);
        }

        return null;
    }

    private bool IsVirtualOrVPNAdapter(NetworkInterface nic)
    {
        string description =
            (nic.Name + " " + nic.Description).ToLowerInvariant();

        string[] excludedTerms =
        {
            "virtual", "vpn", "wireguard", "wintun", "loopback",
            "vmware", "virtualbox", "vbox", "hamachi", "tailscale",
            "zerotier", "tap-windows", "docker", "wsl"
        };

        foreach (string term in excludedTerms)
        {
            if (description.Contains(term))
                return true;
        }

        return false;
    }

    private bool IsPrivateIPv4(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();

        return bytes[0] == 10 ||
               (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
               (bytes[0] == 192 && bytes[1] == 168);
    }

    // LAN HOST: starts immediately without router discovery.
    public bool StartDirectHost()
    {
        if (!CanStart())
            return false;

        PrepareHostNetworkData();
        return StartDirectHostInternal();
    }

    // INTERNET HOST: discover public IP and try to open the UDP port on the router.
    // The host still starts if UPnP is unavailable, so LAN play remains usable.
    public async Task<bool> StartDirectHostAsync()
    {
        if (!CanStart())
            return false;

        if (isPreparingHost)
        {
            SetStatus("Internet host setup is already running.");
            return false;
        }

        isPreparingHost = true;
        PrepareHostNetworkData();

        SetStatus("Checking public IP and router port forwarding...");

        try
        {
            Task<string> publicIpTask =
                DirectInternetHelper.DiscoverPublicIPv4Async();

            Task<UpnpPortMappingResult> mappingTask =
                DirectInternetHelper.TryCreatePortMappingAsync(
                    LocalIPv4Address,
                    port,
                    port
                );

            await Task.WhenAll(publicIpTask, mappingTask);

            PublicIPv4Address = publicIpTask.Result;

            UpnpPortMappingResult mapping = mappingTask.Result;

            IsUpnpMapped = mapping != null && mapping.Success;

            if (IsUpnpMapped)
            {
                upnpControlUrl = mapping.ControlUrl;
                upnpServiceType = mapping.ServiceType;
                PublicPort = mapping.ExternalPort;

                InternetSetupStatus = mapping.Message;

                Debug.Log("[Direct] " + mapping.Message);

                if (!string.IsNullOrEmpty(mapping.RouterWanAddress) &&
                    !string.IsNullOrEmpty(PublicIPv4Address) &&
                    !string.Equals(
                        mapping.RouterWanAddress,
                        PublicIPv4Address,
                        StringComparison.OrdinalIgnoreCase))
                {
                    InternetSetupStatus +=
                        " Router WAN IP (" + mapping.RouterWanAddress +
                        ") differs from STUN IP; double NAT or CGNAT may be present.";
                }
            }
            else
            {
                PublicPort = port;
                InternetSetupStatus = mapping != null
                    ? mapping.Message
                    : "UPnP mapping could not be attempted. Manual UDP port forwarding may be needed.";

                Debug.LogWarning("[Direct] " + InternetSetupStatus);
            }

            if (string.IsNullOrEmpty(PublicIPv4Address))
            {
                InternetSetupStatus +=
                    " Public IP discovery failed; check outbound UDP/STUN access.";
            }
            else if (IsSharedOrPrivateAddress(PublicIPv4Address))
            {
                InternetSetupStatus +=
                    " The detected address is private/shared. CGNAT or upstream NAT is likely.";
            }

            bool started = StartDirectHostInternal();

            if (started)
            {
                string publicAddress = string.IsNullOrEmpty(PublicIPv4Address)
                    ? "unavailable"
                    : PublicIPv4Address + ":" + PublicPort;

                SetStatus(
                    "Direct host ready. Internet endpoint: " + publicAddress +
                    (IsUpnpMapped ? " (UPnP mapped)." : " (manual forwarding may be required).")
                );
            }
            else if (IsUpnpMapped)
            {
                await RemoveUpnpMappingAsync();
            }

            return started;
        }
        catch (Exception ex)
        {
            InternetSetupStatus =
                "Automatic Internet setup failed: " + ex.Message +
                " Manual UDP port forwarding may be needed.";

            Debug.LogWarning("[Direct] " + InternetSetupStatus);

            // Do not block LAN hosting if Internet discovery fails.
            bool started = StartDirectHostInternal();

            if (!started && IsUpnpMapped)
                await RemoveUpnpMappingAsync();

            return started;
        }
        finally
        {
            isPreparingHost = false;
        }
    }

    private void PrepareHostNetworkData()
    {
        RefreshLocalIP();

        PublicIPv4Address = null;
        PublicPort = port;
        InternetSetupStatus = "Internet endpoint has not been checked.";
        IsUpnpMapped = false;
        upnpControlUrl = null;
        upnpServiceType = null;
    }

    private bool IsSharedOrPrivateAddress(string address)
    {
        if (!IPAddress.TryParse(address, out IPAddress parsed))
            return true;

        byte[] b = parsed.GetAddressBytes();

        if (b.Length != 4)
            return true;

        return b[0] == 10 ||
               (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
               (b[0] == 192 && b[1] == 168) ||
               (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||
               (b[0] == 169 && b[1] == 254) ||
               b[0] == 127 ||
               b[0] == 0 ||
               b[0] >= 224;
    }

    private bool StartDirectHostInternal()
    {
        if (!CanStart(allowPreparingHost: true))
            return false;

        if (port < 1 || port > 65535)
        {
            SetStatus("Invalid host port. Use 1-65535.");
            return false;
        }

        try
        {
            // The host's local client connects to localhost.
            // The server listens on all interfaces for LAN and forwarded traffic.
            transport.SetConnectionData(
                "127.0.0.1",
                (ushort)port,
                "0.0.0.0"
            );

            networkManager.NetworkConfig.ConnectionApproval = true;
            networkManager.ConnectionApprovalCallback = ApproveConnection;

            isDirectSession = true;

            if (!networkManager.StartHost())
            {
                isDirectSession = false;
                SetStatus("Failed to start direct host.");
                return false;
            }

            SetStatus("Direct host started. Waiting for players.");
            Debug.Log("[Direct] LAN IP: " + LocalIPv4Address);
            Debug.Log("[Direct] Public IP: " + PublicIPv4Address);
            Debug.Log("[Direct] Internal UDP port: " + port);
            Debug.Log("[Direct] External UDP port: " + PublicPort);

            return true;
        }
        catch (Exception ex)
        {
            isDirectSession = false;
            SetStatus("Direct host error: " + ex.Message);
            Debug.LogException(ex);
            return false;
        }
    }

    // DIRECT CLIENT
    public bool JoinDirect(string hostAddress, int remotePort)
    {
        if (!CanStart())
            return false;

        if (remotePort < 1 || remotePort > 65535)
        {
            SetStatus("Invalid port. Use 1-65535.");
            return false;
        }

        if (string.IsNullOrWhiteSpace(hostAddress) ||
            !IPAddress.TryParse(hostAddress.Trim(), out IPAddress parsedAddress) ||
            parsedAddress.AddressFamily != AddressFamily.InterNetwork)
        {
            SetStatus("Enter a valid IPv4 address.");
            return false;
        }

        try
        {
            transport.SetConnectionData(
                parsedAddress.ToString(),
                (ushort)remotePort
            );

            networkManager.NetworkConfig.ConnectionApproval = true;
            isDirectSession = true;

            if (!networkManager.StartClient())
            {
                isDirectSession = false;
                SetStatus("Failed to start direct client.");
                return false;
            }

            SetStatus("Connecting to " + parsedAddress + ":" + remotePort + "...");

            if (connectionRoutine != null)
                StopCoroutine(connectionRoutine);

            connectionRoutine = StartCoroutine(WaitForConnection());
            return true;
        }
        catch (Exception ex)
        {
            isDirectSession = false;
            SetStatus("Direct join error: " + ex.Message);
            Debug.LogException(ex);
            return false;
        }
    }

    // Maximum four players, including the host.
    private void ApproveConnection(
        NetworkManager.ConnectionApprovalRequest request,
        NetworkManager.ConnectionApprovalResponse response)
    {
        int currentPlayers = networkManager.ConnectedClientsList.Count;
        bool hasRoom = currentPlayers < maxPlayers;

        response.Approved = hasRoom;
        response.CreatePlayerObject = hasRoom;

        Debug.Log(
            "[Direct] Connection request: " +
            (hasRoom ? "approved" : "rejected - room full")
        );
    }

    private IEnumerator WaitForConnection()
    {
        float remaining = connectionTimeout;

        while (remaining > 0f)
        {
            if (networkManager == null || !networkManager.IsListening)
            {
                connectionRoutine = null;
                yield break;
            }

            if (networkManager.IsConnectedClient)
            {
                connectionRoutine = null;
                yield break;
            }

            remaining -= Time.unscaledDeltaTime;
            yield return null;
        }

        if (networkManager != null &&
            networkManager.IsClient &&
            !networkManager.IsConnectedClient)
        {
            networkManager.Shutdown();
            isDirectSession = false;
            SetStatus("Connection timed out. Check host IP, public port and firewall.");
        }

        connectionRoutine = null;
    }

    private void OnClientConnected(ulong clientId)
    {
        if (!isDirectSession || networkManager == null)
            return;

        if (clientId == networkManager.LocalClientId)
        {
            if (connectionRoutine != null)
            {
                StopCoroutine(connectionRoutine);
                connectionRoutine = null;
            }

            SetStatus(
                networkManager.IsHost
                    ? "Direct host ready. Waiting for players."
                    : "Connected to direct host."
            );

            return;
        }

        if (networkManager.IsServer)
        {
            int count = networkManager.ConnectedClientsList.Count;
            SetStatus("Direct players connected: " + count + "/" + maxPlayers);
        }
    }

    private void OnClientDisconnected(ulong clientId)
    {
        if (!isDirectSession || networkManager == null)
            return;

        if (!networkManager.IsServer &&
            clientId == networkManager.LocalClientId)
        {
            SetStatus("Disconnected from direct host.");
            return;
        }

        if (networkManager.IsServer)
        {
            int count = networkManager.ConnectedClientsList.Count;
            SetStatus("Player disconnected. Players: " + count + "/" + maxPlayers);
        }
    }

    public void Disconnect()
    {
        if (!isDirectSession)
            return;

        bool wasHost = networkManager != null && networkManager.IsServer;

        isDirectSession = false;

        if (connectionRoutine != null)
        {
            StopCoroutine(connectionRoutine);
            connectionRoutine = null;
        }

        if (networkManager != null && networkManager.IsListening)
            networkManager.Shutdown();

        if (wasHost)
            PlayerNetwork.ResetServerMatchVoiceChannel();

        if (wasHost && IsUpnpMapped)
            _ = RemoveUpnpMappingAsync();

        SetStatus("Direct connection closed.");
    }

    private async Task RemoveUpnpMappingAsync()
    {
        if (!IsUpnpMapped)
            return;

        IsUpnpMapped = false;

        try
        {
            await DirectInternetHelper.TryDeletePortMappingAsync(
                upnpControlUrl,
                upnpServiceType,
                PublicPort
            );

            Debug.Log("[Direct] Requested UPnP port mapping removal.");
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[Direct] UPnP mapping cleanup failed: " + ex.Message);
        }
    }

    private bool CanStart(bool allowPreparingHost = false)
    {
        if (networkManager == null || transport == null)
        {
            SetStatus("NetworkManager or UnityTransport missing.");
            return false;
        }

        if (isPreparingHost && !allowPreparingHost)
        {
            SetStatus("Internet host setup is still running.");
            return false;
        }

        if (networkManager.IsListening)
        {
            SetStatus("Already hosting or connected.");
            return false;
        }

        return true;
    }

    private void SetStatus(string message)
    {
        Debug.Log("[Direct] " + message);
        StatusChanged?.Invoke(message);
    }
}
