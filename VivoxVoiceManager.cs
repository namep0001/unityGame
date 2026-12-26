using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Unity.Services.Authentication;
using Unity.Services.Core;
using Unity.Services.Vivox;
using UnityEngine;

/// <summary>
/// Owns the local Vivox login and the one private voice channel for the current NGO match.
/// This component is independent of whether gameplay uses Direct Play, LAN, or Relay.
/// </summary>
[DisallowMultipleComponent]
public class VivoxVoiceManager : MonoBehaviour
{
    public static VivoxVoiceManager Instance { get; private set; }

    public event Action ParticipantsChanged;
    public event Action InputDevicesChanged;
    public event Action VoiceConnectionChanged;

    public bool IsLoggedIn =>
        VivoxService.Instance != null && VivoxService.Instance.IsLoggedIn;

    public bool IsInMatchVoiceChannel =>
        !string.IsNullOrEmpty(joinedChannelName);

    public string JoinedChannelName => joinedChannelName;
    public string StatusMessage { get; private set; } = "Waiting for a match connection.";
    public string LastError { get; private set; }
    public string LastErrorSummary { get; private set; }

    private string joinedChannelName;
    private int sessionGeneration;
    private Task initializationTask;
    private Task currentJoinTask;
    private readonly List<VivoxInputDevice> inputDevices = new List<VivoxInputDevice>();
    private bool vivoxEventsBound;

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }

        Instance = this;
    }

    private void OnEnable()
    {
        PlayerNetwork.LocalMatchVoiceChannelReady += OnLocalMatchVoiceChannelReady;
        PlayerNetwork.LocalPlayerDespawned += OnLocalPlayerDespawned;
    }

    private void Start()
    {
        // Covers the case where this component becomes active after the player spawned.
        PlayerNetwork[] players = FindObjectsOfType<PlayerNetwork>();
        foreach (PlayerNetwork player in players)
        {
            if (player != null && player.IsOwner &&
                !string.IsNullOrEmpty(player.MatchVoiceChannelName))
            {
                OnLocalMatchVoiceChannelReady(player);
                break;
            }
        }
    }

    private void OnDisable()
    {
        PlayerNetwork.LocalMatchVoiceChannelReady -= OnLocalMatchVoiceChannelReady;
        PlayerNetwork.LocalPlayerDespawned -= OnLocalPlayerDespawned;
        UnbindVivoxEvents();
    }

    private void OnDestroy()
    {
        if (Instance == this)
            Instance = null;
    }

    private async void OnLocalMatchVoiceChannelReady(PlayerNetwork player)
    {
        if (player == null || !player.IsOwner)
            return;

        string channelName = player.MatchVoiceChannelName;
        if (string.IsNullOrWhiteSpace(channelName))
            return;

        try
        {
            LastError = null;
            LastErrorSummary = null;
            SetStatus("Preparing voice services...");
            await JoinMatchVoiceAsync(player, channelName);
        }
        catch (Exception exception)
        {
            LastError = exception.ToString();
            LastErrorSummary = exception.GetType().Name + ": " + exception.Message;
            SetStatus("Voice initialization failed. Check the Console.");
            Debug.LogError("[Vivox] Could not join match voice: " + exception);
        }
    }

    private async void OnLocalPlayerDespawned(PlayerNetwork player)
    {
        if (player == null || !player.IsOwner)
            return;

        try
        {
            await LeaveMatchVoiceAsync();
        }
        catch (Exception exception)
        {
            Debug.LogWarning("[Vivox] Could not leave voice channel cleanly: " + exception.Message);
        }
    }

    public async Task JoinMatchVoiceAsync(PlayerNetwork localPlayer, string channelName)
    {
        if (localPlayer == null || !localPlayer.IsOwner)
            throw new ArgumentException("A local owned PlayerNetwork is required.", nameof(localPlayer));

        if (string.IsNullOrWhiteSpace(channelName))
            throw new ArgumentException("The match voice channel name is empty.", nameof(channelName));

        int generation = sessionGeneration;

        if (currentJoinTask != null && !currentJoinTask.IsCompleted)
        {
            await currentJoinTask;

            if (generation != sessionGeneration)
                return;

            if (joinedChannelName == channelName)
                return;
        }

        if (generation != sessionGeneration || !localPlayer.IsSpawned)
            return;

        currentJoinTask = JoinMatchVoiceInternalAsync(localPlayer, channelName, generation);
        await currentJoinTask;
    }

    private async Task JoinMatchVoiceInternalAsync(
        PlayerNetwork localPlayer,
        string channelName,
        int generation)
    {
        await EnsureVivoxReadyAsync(localPlayer.PlayerDisplayName);

        if (generation != sessionGeneration || localPlayer == null || !localPlayer.IsSpawned)
            return;

        // Unity Authentication PlayerId is also used as the Vivox participant PlayerId.
        localPlayer.SetVivoxPlayerId(AuthenticationService.Instance.PlayerId);

        if (joinedChannelName == channelName)
            return;

        if (!string.IsNullOrEmpty(joinedChannelName))
            await LeaveMatchVoiceCoreAsync();

        if (generation != sessionGeneration || !localPlayer.IsSpawned)
            return;

        IVivoxService vivox = VivoxService.Instance;
        if (vivox == null || !vivox.IsLoggedIn)
            throw new InvalidOperationException(
                "Vivox service is unavailable or not logged in after initialization."
            );

        await vivox.JoinGroupChannelAsync(
            channelName,
            ChatCapability.AudioOnly
        );

        // A disconnect/abandon may have happened while JoinGroupChannelAsync was awaiting.
        // Leave immediately instead of keeping a voice session after gameplay has ended.
        if (generation != sessionGeneration || !localPlayer.IsSpawned)
        {
            IVivoxService joinedService = VivoxService.Instance;
            if (joinedService != null && joinedService.IsLoggedIn &&
                joinedService.ActiveChannels.ContainsKey(channelName))
            {
                await joinedService.LeaveChannelAsync(channelName);
            }

            return;
        }

        joinedChannelName = channelName;
        IVivoxService activeService = VivoxService.Instance;
        int availableMicrophoneCount =
            activeService != null && activeService.IsLoggedIn
                ? activeService.AvailableInputDevices.Count
                : 0;

        SetStatus("Connected to match voice. Microphones: " +
                  availableMicrophoneCount);
        RefreshInputDevices();
        BindVivoxEvents();
        ParticipantsChanged?.Invoke();
        VoiceConnectionChanged?.Invoke();

        Debug.Log("[Vivox] Joined match voice channel: " + channelName);
    }

    private async Task EnsureVivoxReadyAsync(string displayName)
    {
        if (initializationTask == null || initializationTask.IsFaulted || initializationTask.IsCanceled)
            initializationTask = InitializeAndLoginAsync(displayName);

        await initializationTask;

        IVivoxService vivox = VivoxService.Instance;
        if (vivox == null)
            throw new InvalidOperationException(
                "VivoxService.Instance is null. Check the Unity Project ID and Vivox configuration."
            );

        // A later lobby name selection can use this method again before the next match.
        if (!vivox.IsLoggedIn)
            await vivox.LoginAsync(new LoginOptions { DisplayName = displayName });
    }

    private async Task InitializeAndLoginAsync(string displayName)
    {
        if (!VivoxRuntimeCredentials.IsConfigured)
        {
            throw new InvalidOperationException(
                "Vivox runtime credentials are missing. Fill in Server, Domain, and " +
                "Issuer in VivoxRuntimeCredentials.cs. This project uses Unity " +
                "Authentication for Vivox access-token generation, so the signing key " +
                "is not required in the client."
            );
        }

        Debug.Log("[Vivox] Unity project ID: " +
                  (string.IsNullOrEmpty(Application.cloudProjectId)
                      ? "<EMPTY>"
                      : Application.cloudProjectId));

        if (string.IsNullOrEmpty(Application.cloudProjectId))
        {
            throw new InvalidOperationException(
                "This build has no Unity Cloud Project ID. Manual Vivox credentials " +
                "remove the need for Editor Services credential sync, but Unity " +
                "Authentication still needs this project's Cloud Project ID."
            );
        }

        SetStatus("Initializing Unity Services...");
        await UnityServicesProfileBootstrapper.InitializeAsync();

        SetStatus("Signing in to Unity Authentication...");
        if (!AuthenticationService.Instance.IsSignedIn)
            await AuthenticationService.Instance.SignInAnonymouslyAsync();

        Debug.Log("[Vivox] Authentication profile: " +
                  AuthenticationService.Instance.Profile);
        Debug.Log("[Vivox] Authenticated PlayerId: " +
                  AuthenticationService.Instance.PlayerId);

        SetStatus("Checking Vivox service...");
        IVivoxService vivox = VivoxService.Instance;

        if (vivox == null)
        {
            throw new InvalidOperationException(
                "VivoxService.Instance is null after Unity Services initialization. " +
                "Confirm Server, Domain, and Issuer are correct in " +
                "VivoxRuntimeCredentials.cs and that Vivox is enabled for the matching " +
                "Unity Dashboard project."
            );
        }

        SetStatus("Initializing Vivox...");
        if (vivox.InitializationState != VivoxInitializationState.Initialized)
            await vivox.InitializeAsync();

        // InitializeAsync may log a setup error without throwing when Vivox isn't
        // configured correctly. Check the service instance and state explicitly.
        vivox = VivoxService.Instance;
        if (vivox == null)
        {
            throw new InvalidOperationException(
                "VivoxService.Instance became null during initialization. " +
                "Check the Unity Dashboard Vivox configuration."
            );
        }

        if (vivox.InitializationState != VivoxInitializationState.Initialized)
        {
            throw new InvalidOperationException(
                "Vivox initialization did not reach Initialized state. Current state: " +
                vivox.InitializationState
            );
        }

        BindVivoxEvents();

        SetStatus("Logging in to Vivox...");
        if (!vivox.IsLoggedIn)
        {
            LoginOptions options = new LoginOptions
            {
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? "Player" : displayName
            };

            await vivox.LoginAsync(options);
        }

        if (!vivox.IsLoggedIn)
            throw new InvalidOperationException(
                "Vivox LoginAsync completed, but the client is still not logged in."
            );

        SetStatus("Vivox login successful. Detecting microphones...");
        RefreshInputDevices();
        VoiceConnectionChanged?.Invoke();
    }

    private void SetStatus(string message)
    {
        StatusMessage = message;
        VoiceConnectionChanged?.Invoke();
        Debug.Log("[Vivox] " + message);
    }

    public async Task LeaveMatchVoiceAsync()
    {
        // Invalidates any initialization/join operation that is still in flight.
        sessionGeneration++;
        await LeaveMatchVoiceCoreAsync();
    }

    private async Task LeaveMatchVoiceCoreAsync()
    {
        string channelToLeave = joinedChannelName;
        if (string.IsNullOrEmpty(channelToLeave))
            return;

        joinedChannelName = null;

        try
        {
            IVivoxService vivox = VivoxService.Instance;
            if (vivox != null && vivox.IsLoggedIn &&
                vivox.ActiveChannels.ContainsKey(channelToLeave))
            {
                await vivox.LeaveChannelAsync(channelToLeave);
            }
        }
        finally
        {
            SetStatus("Left match voice channel.");
            ParticipantsChanged?.Invoke();
            VoiceConnectionChanged?.Invoke();
        }
    }

    public VivoxParticipant GetParticipant(PlayerNetwork player)
    {
        IVivoxService vivox = VivoxService.Instance;
        if (player == null || string.IsNullOrEmpty(player.VivoxPlayerId) ||
            string.IsNullOrEmpty(joinedChannelName) || vivox == null ||
            !vivox.IsLoggedIn)
            return null;

        if (!vivox.ActiveChannels.TryGetValue(
                joinedChannelName,
                out var participants))
            return null;

        foreach (VivoxParticipant participant in participants)
        {
            if (participant.PlayerId == player.VivoxPlayerId)
                return participant;
        }

        return null;
    }

    public bool IsParticipantSpeaking(PlayerNetwork player)
    {
        VivoxParticipant participant = GetParticipant(player);
        return participant != null && participant.SpeechDetected;
    }

    public void SetParticipantMuted(PlayerNetwork player, bool muted)
    {
        VivoxParticipant participant = GetParticipant(player);
        if (participant == null)
            return;

        // The local player's own row controls the microphone input. Remote rows
        // use Vivox local mute, which only affects what this client hears.
        if (participant.IsSelf)
        {
            SetMicrophoneMuted(muted);
            return;
        }

        if (muted)
            participant.MutePlayerLocally();
        else
            participant.UnmutePlayerLocally();

        ParticipantsChanged?.Invoke();
    }

    public void SetMicrophoneMuted(bool muted)
    {
        IVivoxService vivox = VivoxService.Instance;
        if (vivox == null || !vivox.IsLoggedIn)
            return;

        if (muted)
            vivox.MuteInputDevice();
        else
            vivox.UnmuteInputDevice();

        ParticipantsChanged?.Invoke();
        VoiceConnectionChanged?.Invoke();
    }

    public void SetParticipantVolume(PlayerNetwork player, float sliderValue)
    {
        VivoxParticipant participant = GetParticipant(player);
        if (participant == null || participant.IsSelf)
            return;

        int vivoxVolume = Mathf.Clamp(Mathf.RoundToInt(sliderValue) - 50, -50, 50);
        participant.SetLocalVolume(vivoxVolume);
    }

    public float GetParticipantVolumeSliderValue(PlayerNetwork player)
    {
        VivoxParticipant participant = GetParticipant(player);
        return participant == null ? 50f : Mathf.Clamp(participant.LocalVolume + 50, 0, 100);
    }

    public bool IsParticipantMuted(PlayerNetwork player)
    {
        VivoxParticipant participant = GetParticipant(player);
        if (participant == null)
            return false;

        return participant.IsSelf
            ? IsInputDeviceMuted
            : participant.IsMuted;
    }

    public bool IsParticipantSelf(PlayerNetwork player)
    {
        VivoxParticipant participant = GetParticipant(player);
        return participant != null && participant.IsSelf;
    }

    public int InputVolumeSliderValue
    {
        get
        {
            IVivoxService vivox = VivoxService.Instance;
            if (vivox == null || !vivox.IsLoggedIn)
                return 50;

            return Mathf.Clamp(vivox.InputDeviceVolume + 50, 0, 100);
        }
    }

    public bool IsInputDeviceMuted
    {
        get
        {
            IVivoxService vivox = VivoxService.Instance;
            return vivox != null && vivox.IsLoggedIn && vivox.IsInputDeviceMuted;
        }
    }

    public void SetMicrophoneVolume(float sliderValue)
    {
        IVivoxService vivox = VivoxService.Instance;
        if (vivox == null || !vivox.IsLoggedIn)
            return;

        int vivoxVolume = Mathf.Clamp(Mathf.RoundToInt(sliderValue) - 50, -50, 50);
        vivox.SetInputDeviceVolume(vivoxVolume);
    }

    public void RefreshInputDevices()
    {
        inputDevices.Clear();

        IVivoxService vivox = VivoxService.Instance;
        if (vivox != null && vivox.IsLoggedIn)
        {
            foreach (VivoxInputDevice device in vivox.AvailableInputDevices)
                inputDevices.Add(device);
        }

        InputDevicesChanged?.Invoke();
    }

    public int InputDeviceCount => inputDevices.Count;

    public string GetInputDeviceName(int index)
    {
        if (index < 0 || index >= inputDevices.Count)
            return string.Empty;

        return inputDevices[index].DeviceName;
    }

    public int GetActiveInputDeviceIndex()
    {
        IVivoxService vivox = VivoxService.Instance;
        if (vivox == null || !vivox.IsLoggedIn)
            return -1;

        VivoxInputDevice activeDevice = vivox.ActiveInputDevice;
        if (activeDevice == null)
            return -1;

        for (int i = 0; i < inputDevices.Count; i++)
        {
            if (inputDevices[i].DeviceID == activeDevice.DeviceID)
                return i;
        }

        return -1;
    }

    public async Task SelectInputDeviceAsync(int index)
    {
        IVivoxService vivox = VivoxService.Instance;
        if (vivox == null || !vivox.IsLoggedIn ||
            index < 0 || index >= inputDevices.Count)
            return;

        VivoxInputDevice selectedDevice = inputDevices[index];

        if (vivox.AvailableInputDevices.Contains(selectedDevice))
            await vivox.SetActiveInputDeviceAsync(selectedDevice);
    }

    private void BindVivoxEvents()
    {
        IVivoxService vivox = VivoxService.Instance;
        if (vivoxEventsBound || vivox == null ||
            vivox.InitializationState != VivoxInitializationState.Initialized)
            return;

        vivox.ParticipantAddedToChannel += OnParticipantAdded;
        vivox.ParticipantRemovedFromChannel += OnParticipantRemoved;
        vivox.AvailableInputDevicesChanged += OnAvailableInputDevicesChanged;
        vivoxEventsBound = true;
    }

    private void UnbindVivoxEvents()
    {
        if (!vivoxEventsBound)
            return;

        IVivoxService vivox = VivoxService.Instance;
        if (vivox != null)
        {
            vivox.ParticipantAddedToChannel -= OnParticipantAdded;
            vivox.ParticipantRemovedFromChannel -= OnParticipantRemoved;
            vivox.AvailableInputDevicesChanged -= OnAvailableInputDevicesChanged;
        }

        vivoxEventsBound = false;
    }

    private void OnParticipantAdded(VivoxParticipant participant)
    {
        if (participant != null && participant.ChannelName == joinedChannelName)
            ParticipantsChanged?.Invoke();
    }

    private void OnParticipantRemoved(VivoxParticipant participant)
    {
        if (participant != null && participant.ChannelName == joinedChannelName)
            ParticipantsChanged?.Invoke();
    }

    private void OnAvailableInputDevicesChanged()
    {
        RefreshInputDevices();
    }
}
