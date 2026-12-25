
using System;
using System.Threading.Tasks;
using UnityEngine;

using Unity.Netcode;
using Unity.Netcode.Transports.UTP;

using Unity.Services.Core;
using Unity.Services.Authentication;
using Unity.Services.Relay;
using Unity.Services.Relay.Models;

public class RelayNGOManager : MonoBehaviour
{
    [Header("Network Configuration")]
    [SerializeField] private NetworkManager networkManager;

    [Range(2, 4)]
    [SerializeField] private int maxPlayers = 4;

    [Header("Testing")]
    [SerializeField] private string joinCodeForTesting;

    public string CurrentJoinCode { get; private set; }

    private UnityTransport transport;
    private bool isBusy;

    private void Awake()
    {
        if (networkManager == null)
            networkManager = FindObjectOfType<NetworkManager>();

        if (networkManager != null)
            transport = networkManager.GetComponent<UnityTransport>();

        if (networkManager == null || transport == null)
        {
            Debug.LogError(
                "[Relay] NetworkManager or UnityTransport missing!"
            );
        }
    }

    private void OnEnable()
    {
        if (networkManager != null)
        {
            networkManager.OnClientConnectedCallback += OnClientConnected;
            networkManager.OnClientDisconnectCallback += OnClientDisconnected;
        }
    }

    private void OnDisable()
    {
        if (networkManager != null)
        {
            networkManager.OnClientConnectedCallback -= OnClientConnected;
            networkManager.OnClientDisconnectCallback -= OnClientDisconnected;
        }
    }

    // Initialize Unity Services and authenticate the player.
    private async Task InitializeServices()
    {
        if (UnityServices.State != ServicesInitializationState.Initialized)
        {
            await UnityServices.InitializeAsync();
        }

        if (!AuthenticationService.Instance.IsSignedIn)
        {
            await AuthenticationService.Instance.SignInAnonymouslyAsync();
        }

        Debug.Log("[Relay] Player authenticated: " +
                  AuthenticationService.Instance.PlayerId);
    }

    // Create a Relay game and become the host.
    public async void CreateGame()
    {
        if (!CanStart())
            return;

        isBusy = true;

        try
        {
            Debug.Log("[Relay] Initializing host...");

            await InitializeServices();

            // Host is not included in maxConnections.
            int maxConnections = maxPlayers - 1;

            Allocation allocation =
                await RelayService.Instance.CreateAllocationAsync(
                    maxConnections
                );

            CurrentJoinCode =
                await RelayService.Instance.GetJoinCodeAsync(
                    allocation.AllocationId
                );

            transport.SetHostRelayData(
                allocation.RelayServer.IpV4,
                (ushort)allocation.RelayServer.Port,
                allocation.AllocationIdBytes,
                allocation.Key,
                allocation.ConnectionData,
                isSecure: true
            );

            if (!networkManager.StartHost())
                throw new Exception("NGO failed to start host.");

            Debug.Log("[Relay] HOST STARTED!");
            Debug.Log("[Relay] JOIN CODE: " + CurrentJoinCode);
        }
        catch (Exception ex)
        {
            Debug.LogError("[Relay] Host creation failed: " + ex);
        }
        finally
        {
            isBusy = false;
        }
    }

    // Join a game using its Relay join code.
    public async void JoinGame(string joinCode)
    {
        await JoinGameAsync(joinCode);
    }

    // Convenient zero-argument method for Inspector UI buttons.
    public async void JoinGameFromInspector()
    {
        await JoinGameAsync(joinCodeForTesting);
    }

    private async Task JoinGameAsync(string joinCode)
    {
        if (!CanStart())
            return;

        if (string.IsNullOrWhiteSpace(joinCode))
        {
            Debug.LogError("[Relay] Join code is empty!");
            return;
        }

        isBusy = true;

        try
        {
            joinCode = joinCode.Trim().ToUpperInvariant();

            Debug.Log("[Relay] Joining game: " + joinCode);

            await InitializeServices();

            JoinAllocation allocation =
                await RelayService.Instance.JoinAllocationAsync(joinCode);

            transport.SetClientRelayData(
                allocation.RelayServer.IpV4,
                (ushort)allocation.RelayServer.Port,
                allocation.AllocationIdBytes,
                allocation.Key,
                allocation.ConnectionData,
                allocation.HostConnectionData,
                isSecure: true
            );

            if (!networkManager.StartClient())
                throw new Exception("NGO failed to start client.");

            Debug.Log("[Relay] Client connection started.");
        }
        catch (Exception ex)
        {
            Debug.LogError("[Relay] Join failed: " + ex);
        }
        finally
        {
            isBusy = false;
        }
    }

    // Disconnect from the current game.
    public void Disconnect()
    {
        if (networkManager != null && networkManager.IsListening)
        {
            networkManager.Shutdown();
            Debug.Log("[Relay] Disconnected.");
        }

        CurrentJoinCode = null;
    }

    private bool CanStart()
    {
        if (isBusy)
        {
            Debug.LogWarning("[Relay] Another connection operation is running.");
            return false;
        }

        if (networkManager == null || transport == null)
        {
            Debug.LogError("[Relay] Missing networking components.");
            return false;
        }

        if (networkManager.IsListening)
        {
            Debug.LogWarning("[Relay] Already connected or hosting.");
            return false;
        }

        return true;
    }

    private void OnClientConnected(ulong clientId)
    {
        Debug.Log("[Relay] Player connected: " + clientId);
    }

    private void OnClientDisconnected(ulong clientId)
    {
        Debug.Log("[Relay] Player disconnected: " + clientId);
    }
}
