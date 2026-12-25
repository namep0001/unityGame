using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;

using UnityEngine;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using Unity.Networking.Transport;

using Unity.Services.Core;
using Unity.Services.Authentication;
using Unity.Services.Relay;
using Unity.Services.Relay.Models;

public class RelayNGOManager : MonoBehaviour
{
    [Header("Network")]
    [SerializeField] private NetworkManager networkManager;

    [Header("Player Limit")]
    [Range(2, 4)]
    [SerializeField] private int maxPlayers = 4;

    [Header("Connection")]
    [SerializeField] private float connectionTimeout = 20f;

    public string CurrentJoinCode { get; private set; }
    public bool IsBusy { get; private set; }

    public event Action<string> StatusChanged;

    private UnityTransport transport;
    private Coroutine connectionRoutine;
    private bool isRelaySession;

    private void Awake()
    {
        if (networkManager == null)
            networkManager = NetworkManager.Singleton;

        if (networkManager == null)
            networkManager = FindObjectOfType<NetworkManager>();

        if (networkManager == null)
        {
            Debug.LogError("[Relay] NetworkManager not found!", this);
            return;
        }

        transport = networkManager.GetComponent<UnityTransport>();

        if (transport == null)
        {
            Debug.LogError("[Relay] UnityTransport not found!", this);
            return;
        }

        networkManager.NetworkConfig.ConnectionApproval = true;

        networkManager.OnClientConnectedCallback += OnClientConnected;
        networkManager.OnClientDisconnectCallback += OnClientDisconnected;
    }

    private void OnDestroy()
    {
        if (networkManager == null)
            return;

        networkManager.OnClientConnectedCallback -= OnClientConnected;
        networkManager.OnClientDisconnectCallback -= OnClientDisconnected;
    }

    private async Task InitializeServicesAsync()
    {
        if (UnityServices.State != ServicesInitializationState.Initialized)
            await UnityServices.InitializeAsync();

        if (!AuthenticationService.Instance.IsSignedIn)
            await AuthenticationService.Instance.SignInAnonymouslyAsync();

        Debug.Log("[Relay] Authenticated player: " +
                  AuthenticationService.Instance.PlayerId);
    }

    // Create a Relay allocation and start the local player as host.
    public async Task<bool> CreateGameAsync()
    {
        if (!CanStart())
            return false;

        IsBusy = true;
        CurrentJoinCode = null;
        SetStatus("Initializing Unity Services...");

        try
        {
            await InitializeServicesAsync();

            // Relay maxConnections excludes the host.
            int maxConnections = maxPlayers - 1;

            SetStatus("Creating Relay allocation...");

            Allocation allocation =
                await RelayService.Instance.CreateAllocationAsync(maxConnections);

            CurrentJoinCode =
                await RelayService.Instance.GetJoinCodeAsync(allocation.AllocationId);

            bool isSecure;
            NetworkEndPoint endpoint = GetEndpointForAllocation(
                allocation.ServerEndpoints,
                allocation.RelayServer.IpV4,
                allocation.RelayServer.Port,
                out isSecure
            );

            string relayAddress = AddressFromEndpoint(endpoint);

            transport.SetHostRelayData(
                relayAddress,
                endpoint.Port,
                allocation.AllocationIdBytes,
                allocation.Key,
                allocation.ConnectionData,
                isSecure
            );

            Debug.Log(
                "[Relay] Host endpoint: " + relayAddress + ":" +
                endpoint.Port + " | Secure: " + isSecure
            );

            networkManager.NetworkConfig.ConnectionApproval = true;
            networkManager.ConnectionApprovalCallback = ApproveConnection;

            isRelaySession = true;

            if (!networkManager.StartHost())
                throw new Exception("NGO failed to start the Relay host.");

            SetStatus("Relay host started. Share the Join Code.");
            Debug.Log("[Relay] Host started. Join Code: " + CurrentJoinCode);

            return true;
        }
        catch (Exception ex)
        {
            isRelaySession = false;
            CurrentJoinCode = null;

            SetStatus("Relay host failed: " + ex.Message);
            Debug.LogException(ex);

            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    // Join an existing Relay allocation using its Join Code.
    public async Task<bool> JoinGameAsync(string joinCode)
    {
        if (!CanStart())
            return false;

        if (string.IsNullOrWhiteSpace(joinCode))
        {
            SetStatus("Enter a Relay Join Code.");
            return false;
        }

        IsBusy = true;
        SetStatus("Initializing Unity Services...");

        try
        {
            await InitializeServicesAsync();

            joinCode = joinCode.Trim().ToUpperInvariant();

            SetStatus("Requesting Relay connection...");

            JoinAllocation allocation =
                await RelayService.Instance.JoinAllocationAsync(joinCode);

            bool isSecure;
            NetworkEndPoint endpoint = GetEndpointForAllocation(
                allocation.ServerEndpoints,
                allocation.RelayServer.IpV4,
                allocation.RelayServer.Port,
                out isSecure
            );

            string relayAddress = AddressFromEndpoint(endpoint);

            transport.SetClientRelayData(
                relayAddress,
                endpoint.Port,
                allocation.AllocationIdBytes,
                allocation.Key,
                allocation.ConnectionData,
                allocation.HostConnectionData,
                isSecure
            );

            Debug.Log(
                "[Relay] Client endpoint: " + relayAddress + ":" +
                endpoint.Port + " | Secure: " + isSecure
            );

            networkManager.NetworkConfig.ConnectionApproval = true;
            isRelaySession = true;

            if (!networkManager.StartClient())
                throw new Exception("NGO failed to start the Relay client.");

            SetStatus("Relay transport started. Waiting for host connection...");

            if (connectionRoutine != null)
                StopCoroutine(connectionRoutine);

            connectionRoutine = StartCoroutine(WaitForConnection());

            return true;
        }
        catch (Exception ex)
        {
            isRelaySession = false;

            SetStatus("Relay join failed: " + ex.Message);
            Debug.LogException(ex);

            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    // Select a secure UDP endpoint only when the installed transport build
    // supports Managed Unity TLS. Otherwise use Relay's legacy UDP endpoint.
    private NetworkEndPoint GetEndpointForAllocation(
        List<RelayServerEndpoint> endpoints,
        string fallbackIp,
        int fallbackPort,
        out bool isSecure)
    {
#if ENABLE_MANAGED_UNITYTLS
        foreach (RelayServerEndpoint endpoint in endpoints)
        {
            if (endpoint.Secure &&
                endpoint.Network == RelayServerEndpoint.NetworkOptions.Udp)
            {
                isSecure = true;
                return NetworkEndPoint.Parse(
                    endpoint.Host,
                    (ushort)endpoint.Port
                );
            }
        }
#endif

        isSecure = false;

        return NetworkEndPoint.Parse(
            fallbackIp,
            (ushort)fallbackPort
        );
    }

    private string AddressFromEndpoint(NetworkEndPoint endpoint)
    {
        return endpoint.Address.Split(':')[0];
    }

    private void ApproveConnection(
        NetworkManager.ConnectionApprovalRequest request,
        NetworkManager.ConnectionApprovalResponse response)
    {
        int currentPlayers = networkManager.ConnectedClientsList.Count;
        bool hasRoom = currentPlayers < maxPlayers;

        response.Approved = hasRoom;
        response.CreatePlayerObject = hasRoom;

        Debug.Log(
            "[Relay] Connection request: " +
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
            isRelaySession = false;
            SetStatus("Relay connection timed out. Check UDP connectivity and the Join Code.");
        }

        connectionRoutine = null;
    }

    private void OnClientConnected(ulong clientId)
    {
        if (!isRelaySession || networkManager == null)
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
                    ? "Relay host connected. Waiting for players."
                    : "Connected to Relay host."
            );

            return;
        }

        if (networkManager.IsServer)
        {
            int count = networkManager.ConnectedClientsList.Count;
            SetStatus("Relay players connected: " + count + "/" + maxPlayers);
        }
    }

    private void OnClientDisconnected(ulong clientId)
    {
        if (!isRelaySession || networkManager == null)
            return;

        if (!networkManager.IsServer &&
            clientId == networkManager.LocalClientId)
        {
            SetStatus("Disconnected from Relay host.");
            return;
        }

        if (networkManager.IsServer)
        {
            int count = networkManager.ConnectedClientsList.Count;
            SetStatus("Relay player disconnected. Players: " + count + "/" + maxPlayers);
        }
    }

    public void Disconnect()
    {
        if (!isRelaySession)
            return;

        isRelaySession = false;
        CurrentJoinCode = null;

        if (connectionRoutine != null)
        {
            StopCoroutine(connectionRoutine);
            connectionRoutine = null;
        }

        bool wasHost = networkManager != null && networkManager.IsServer;

        if (networkManager != null && networkManager.IsListening)
            networkManager.Shutdown();

        if (wasHost)
            PlayerNetwork.ResetServerMatchVoiceChannel();

        SetStatus("Relay connection closed.");
    }

    private bool CanStart()
    {
        if (IsBusy)
        {
            SetStatus("A Relay operation is already running.");
            return false;
        }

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
        Debug.Log("[Relay] " + message);
        StatusChanged?.Invoke(message);
    }
}
