
using System;
using System.Collections;
using System.Net;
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

    private UnityTransport transport;
    private Coroutine connectionRoutine;

    public event Action<string> StatusChanged;

    private void Awake()
    {
        if (networkManager == null)
            networkManager = NetworkManager.Singleton;

        if (networkManager == null)
        {
            Debug.LogError("[Direct] NetworkManager not found!");
            return;
        }

        transport = networkManager.GetComponent<UnityTransport>();

        if (transport == null)
        {
            Debug.LogError("[Direct] UnityTransport not found!");
            return;
        }

        networkManager.OnClientConnectedCallback += OnClientConnected;
        networkManager.OnClientDisconnectCallback += OnClientDisconnected;
    }

    private void OnDestroy()
    {
        if (networkManager != null)
        {
            networkManager.OnClientConnectedCallback -= OnClientConnected;
            networkManager.OnClientDisconnectCallback -= OnClientDisconnected;
        }
    }

    // HOST
    public void StartDirectHost()
    {
        if (!CanStart())
            return;

        if (port < 1 || port > 65535)
        {
            SetStatus("Invalid port!");
            return;
        }

        try
        {
            // Listen on every network interface.
            transport.SetConnectionData(
                "127.0.0.1",
                (ushort)port,
                "0.0.0.0"
            );

            // Enforce the maximum of four players.
            networkManager.NetworkConfig.ConnectionApproval = true;
            networkManager.ConnectionApprovalCallback = ApproveConnection;

            if (!networkManager.StartHost())
            {
                SetStatus("Failed to start host.");
                return;
            }

            SetStatus(
                "Direct host started. Port: " + port
            );

            Debug.Log("[Direct] Host listening on UDP " + port);
        }
        catch (Exception ex)
        {
            SetStatus("Host error: " + ex.Message);
            Debug.LogException(ex);
        }
    }

    // CLIENT
    public void JoinDirect(string hostAddress)
    {
        if (!CanStart())
            return;

        if (port < 1 || port > 65535)
        {
            SetStatus("Invalid port!");
            return;
        }

        hostAddress = hostAddress.Trim();

        if (!IPAddress.TryParse(hostAddress, out IPAddress parsedAddress) ||
            parsedAddress.AddressFamily != AddressFamily.InterNetwork)
        {
            SetStatus("Enter a valid IPv4 address!");
            return;
        }

        try
        {
            // Connect directly to the host.
            transport.SetConnectionData(
                parsedAddress.ToString(),
                (ushort)port
            );

            networkManager.NetworkConfig.ConnectionApproval = true;

            if (!networkManager.StartClient())
            {
                SetStatus("Failed to start client.");
                return;
            }

            SetStatus(
                "Connecting to " + hostAddress + ":" + port + "..."
            );

            if (connectionRoutine != null)
                StopCoroutine(connectionRoutine);

            connectionRoutine = StartCoroutine(
                WaitForConnection()
            );
        }
        catch (Exception ex)
        {
            SetStatus("Join error: " + ex.Message);
            Debug.LogException(ex);
        }
    }

    // PLAYER LIMIT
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
            (hasRoom ? "Approved" : "Rejected - Room full")
        );
    }

    // CONNECTION TIMEOUT
    private IEnumerator WaitForConnection()
    {
        float remaining = connectionTimeout;

        while (remaining > 0f)
        {
            if (networkManager == null || !networkManager.IsListening)
                yield break;

            if (networkManager.IsConnectedClient)
                yield break;

            remaining -= Time.unscaledDeltaTime;
            yield return null;
        }

        if (networkManager != null &&
            networkManager.IsClient &&
            !networkManager.IsConnectedClient)
        {
            Debug.LogWarning("[Direct] Connection timed out.");

            networkManager.Shutdown();

            SetStatus(
                "Connection timed out. Check host IP and firewall."
            );
        }

        connectionRoutine = null;
    }

    // CONNECTION EVENTS
    private void OnClientConnected(ulong clientId)
    {
        if (networkManager == null)
            return;

        if (clientId == networkManager.LocalClientId)
        {
            if (connectionRoutine != null)
            {
                StopCoroutine(connectionRoutine);
                connectionRoutine = null;
            }

            if (networkManager.IsHost)
                SetStatus("Host ready! Waiting for players.");
            else
                SetStatus("Successfully connected to host!");

            return;
        }

        if (networkManager.IsServer)
        {
            int count = networkManager.ConnectedClientsList.Count;

            SetStatus(
                "Player connected: " + count + "/" + maxPlayers
            );
        }
    }

    private void OnClientDisconnected(ulong clientId)
    {
        if (networkManager == null)
            return;

        if (!networkManager.IsServer &&
            clientId == networkManager.LocalClientId)
        {
            SetStatus("Disconnected from host.");
            return;
        }

        if (networkManager.IsServer)
        {
            int count = networkManager.ConnectedClientsList.Count;

            SetStatus(
                "Player disconnected. Players: " +
                count + "/" + maxPlayers
            );
        }
    }

    // DISCONNECT
    public void Disconnect()
    {
        if (networkManager != null && networkManager.IsListening)
        {
            networkManager.Shutdown();
            SetStatus("Disconnected.");
        }

        if (connectionRoutine != null)
        {
            StopCoroutine(connectionRoutine);
            connectionRoutine = null;
        }
    }

    private bool CanStart()
    {
        if (networkManager == null || transport == null)
        {
            SetStatus("Networking components missing!");
            return false;
        }

        if (networkManager.IsListening)
        {
            SetStatus("Already hosting or connected!");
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
