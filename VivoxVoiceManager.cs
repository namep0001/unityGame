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
            SetStatus("Preparing voice services...");
            await JoinMatchVoiceAsync(player, channelName);
        }
        catch (Exception exception)
        {
            LastError = exception.ToString();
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

        await VivoxService.Instance.JoinGroupChannelAsync(
            channelName,
            ChatCapability.AudioOnly
        );

        // A disconnect/abandon may have happened while JoinGroupChannelAsync was awaiting.
        // Leave immediately instead of keeping a voice session after gameplay has ended.
        if (generation != sessionGeneration || !localPlayer.IsSpawned)
        {
            if (VivoxService.Instance.IsLoggedIn &&
                VivoxService.Instance.ActiveChannels.ContainsKey(channelName))
            {
                await VivoxService.Instance.LeaveChannelAsync(channelName);
            }

            return;
        }

        joinedChannelName = channelName;
        SetStatus("Connected to match voice. Microphones: " +
                  VivoxService.Instance.AvailableInputDevices.Count);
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

        // A later lobby name selection can use this method again before the next match.
        if (!VivoxService.Instance.IsLoggedIn)
            await VivoxService.Instance.LoginAsync(new LoginOptions { DisplayName = displayName });
    }

    private async Task InitializeAndLoginAsync(string displayName)
    {
        SetStatus("Initializing Unity Services...");
        await UnityServicesProfileBootstrapper.InitializeAsync();

        SetStatus("Signing in to Unity Authentication...");
        if (!AuthenticationService.Instance.IsSignedIn)
            await AuthenticationService.Instance.SignInAnonymouslyAsync();

        Debug.Log("[Vivox] Authenticated PlayerId: " +
                  AuthenticationService.Instance.PlayerId);

        SetStatus("Initializing Vivox...");
        if (VivoxService.Instance.InitializationState != VivoxInitializationState.Initialized)
            await VivoxService.Instance.InitializeAsync();

        BindVivoxEvents();

        SetStatus("Logging in to Vivox...");
        if (!VivoxService.Instance.IsLoggedIn)
        {
            LoginOptions options = new LoginOptions
            {
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? "Player" : displayName
            };

            await VivoxService.Instance.LoginAsync(options);
        }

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
            if (VivoxService.Instance.IsLoggedIn &&
                VivoxService.Instance.ActiveChannels.ContainsKey(channelToLeave))
            {
                await VivoxService.Instance.LeaveChannelAsync(channelToLeave);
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
        if (player == null || string.IsNullOrEmpty(player.VivoxPlayerId) ||
            string.IsNullOrEmpty(joinedChannelName) ||
            !VivoxService.Instance.IsLoggedIn)
            return null;

        if (!VivoxService.Instance.ActiveChannels.TryGetValue(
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
        if (!VivoxService.Instance.IsLoggedIn)
            return;

        if (muted)
            VivoxService.Instance.MuteInputDevice();
        else
            VivoxService.Instance.UnmuteInputDevice();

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
            if (!VivoxService.Instance.IsLoggedIn)
                return 50;

            return Mathf.Clamp(VivoxService.Instance.InputDeviceVolume + 50, 0, 100);
        }
    }

    public bool IsInputDeviceMuted =>
        VivoxService.Instance.IsLoggedIn && VivoxService.Instance.IsInputDeviceMuted;

    public void SetMicrophoneVolume(float sliderValue)
    {
        if (!VivoxService.Instance.IsLoggedIn)
            return;

        int vivoxVolume = Mathf.Clamp(Mathf.RoundToInt(sliderValue) - 50, -50, 50);
        VivoxService.Instance.SetInputDeviceVolume(vivoxVolume);
    }

    public void RefreshInputDevices()
    {
        inputDevices.Clear();

        if (VivoxService.Instance.IsLoggedIn)
        {
            foreach (VivoxInputDevice device in VivoxService.Instance.AvailableInputDevices)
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
        VivoxInputDevice activeDevice = VivoxService.Instance.ActiveInputDevice;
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
        if (!VivoxService.Instance.IsLoggedIn ||
            index < 0 || index >= inputDevices.Count)
            return;

        VivoxInputDevice selectedDevice = inputDevices[index];

        if (VivoxService.Instance.AvailableInputDevices.Contains(selectedDevice))
            await VivoxService.Instance.SetActiveInputDeviceAsync(selectedDevice);
    }

    private void BindVivoxEvents()
    {
        if (vivoxEventsBound || VivoxService.Instance.InitializationState != VivoxInitializationState.Initialized)
            return;

        VivoxService.Instance.ParticipantAddedToChannel += OnParticipantAdded;
        VivoxService.Instance.ParticipantRemovedFromChannel += OnParticipantRemoved;
        VivoxService.Instance.AvailableInputDevicesChanged += OnAvailableInputDevicesChanged;
        vivoxEventsBound = true;
    }

    private void UnbindVivoxEvents()
    {
        if (!vivoxEventsBound)
            return;

        VivoxService.Instance.ParticipantAddedToChannel -= OnParticipantAdded;
        VivoxService.Instance.ParticipantRemovedFromChannel -= OnParticipantRemoved;
        VivoxService.Instance.AvailableInputDevicesChanged -= OnAvailableInputDevicesChanged;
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
