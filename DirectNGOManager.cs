using System;
using System.Collections;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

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
    [SerializeField] private float connectionTimeout = 15f;

    public int Port => port;
    public string LocalIPv4Address { get; private set; }

    public event Action<string> StatusChanged;

    private UnityTransport transport;
    private Coroutine connectionRoutine;
    private bool isDirectSession;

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

        // Keep this setting identical on host and clients.
        networkManager.NetworkConfig.ConnectionApproval = true;

        networkManager.OnClientConnectedCallback += OnClientConnected;
        networkManager.OnClientDisconnectCallback += OnClientDisconnected;

        RefreshLocalIP();
    }

    private void OnDestroy()
    {
        if (networkManager == null)
            return;

        networkManager.OnClientConnectedCallback -= OnClientConnected;
        networkManager.OnClientDisconnectCallback -= OnClientDisconnected;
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

    // DIRECT HOST
    public bool StartDirectHost()
    {
        if (!CanStart())
            return false;

        if (port < 1 || port > 65535)
        {
            SetStatus("Invalid host port. Use 1-65535.");
            return false;
        }

        try
        {
            RefreshLocalIP();

            // The host's local client connects to localhost.
            // The server listens on all network interfaces for LAN clients.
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
            Debug.Log("[Direct] Listening on UDP port " + port);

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
            SetStatus("Connection timed out. Check host IP, port and firewall.");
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

        isDirectSession = false;

        if (connectionRoutine != null)
        {
            StopCoroutine(connectionRoutine);
            connectionRoutine = null;
        }

        if (networkManager != null && networkManager.IsListening)
            networkManager.Shutdown();

        SetStatus("Direct connection closed.");
    }

    private bool CanStart()
    {
        if (networkManager == null || transport == null)
        {
            SetStatus("NetworkManager or UnityTransport missing.");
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
