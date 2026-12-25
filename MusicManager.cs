using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

[Serializable]
public struct MusicSyncState : INetworkSerializable, IEquatable<MusicSyncState>
{
    public bool isActive;
    public int trackIndex;
    public byte phase; // 0 = playing, 1 = paused

    public double phaseStartServerTime;
    public double phaseEndServerTime;
    public double nextPhaseEndServerTime;

    // Song position, in seconds, at phaseStartServerTime.
    public float trackPositionSeconds;

    public int sequence;

    public void NetworkSerialize<T>(BufferSerializer<T> serializer)
        where T : IReaderWriter
    {
        serializer.SerializeValue(ref isActive);
        serializer.SerializeValue(ref trackIndex);
        serializer.SerializeValue(ref phase);
        serializer.SerializeValue(ref phaseStartServerTime);
        serializer.SerializeValue(ref phaseEndServerTime);
        serializer.SerializeValue(ref nextPhaseEndServerTime);
        serializer.SerializeValue(ref trackPositionSeconds);
        serializer.SerializeValue(ref sequence);
    }

    public bool Equals(MusicSyncState other)
    {
        return isActive == other.isActive
            && trackIndex == other.trackIndex
            && phase == other.phase
            && phaseStartServerTime.Equals(other.phaseStartServerTime)
            && phaseEndServerTime.Equals(other.phaseEndServerTime)
            && nextPhaseEndServerTime.Equals(other.nextPhaseEndServerTime)
            && trackPositionSeconds.Equals(other.trackPositionSeconds)
            && sequence == other.sequence;
    }

    public override bool Equals(object obj)
    {
        return obj is MusicSyncState other && Equals(other);
    }

    public override int GetHashCode()
    {
        unchecked
        {
            int hash = isActive ? 1 : 0;
            hash = (hash * 397) ^ trackIndex;
            hash = (hash * 397) ^ phase;
            hash = (hash * 397) ^ phaseStartServerTime.GetHashCode();
            hash = (hash * 397) ^ phaseEndServerTime.GetHashCode();
            hash = (hash * 397) ^ nextPhaseEndServerTime.GetHashCode();
            hash = (hash * 397) ^ trackPositionSeconds.GetHashCode();
            hash = (hash * 397) ^ sequence;
            return hash;
        }
    }
}

[DisallowMultipleComponent]
[RequireComponent(typeof(NetworkObject))]
[RequireComponent(typeof(AudioSource))]
public class MusicManager : NetworkBehaviour
{
    private const byte PlayingPhase = 0;
    private const byte PausedPhase = 1;

    [Header("Music Playlist")]
    [Tooltip("Every player build must have the same clips in the same list order.")]
    [SerializeField] private List<AudioClip> musicTracks = new List<AudioClip>();

    [Tooltip("Optional. If empty, the AudioSource on this GameObject is used.")]
    [SerializeField] private AudioSource musicSource;

    [SerializeField, Range(0f, 1f)] private float musicVolume = 0.8f;
    [SerializeField] private bool loopSelectedTrack = true;

    [Header("Random Music Playing Time")]
    [Tooltip("Minimum time the music plays before it pauses.")]
    [SerializeField, Min(0.5f)] private float minimumPlaySeconds = 12f;

    [Tooltip("Maximum time the music plays before it pauses.")]
    [SerializeField, Min(0.5f)] private float maximumPlaySeconds = 25f;

    [Header("Random Music Pause Time")]
    [Tooltip("Minimum time the music stays paused.")]
    [SerializeField, Min(0.25f)] private float minimumPauseSeconds = 3f;

    [Tooltip("Maximum time the music stays paused.")]
    [SerializeField, Min(0.25f)] private float maximumPauseSeconds = 7f;

    [Header("Testing")]
    [Tooltip("When enabled, the Host starts music as soon as this NetworkObject spawns.")]
    [SerializeField] private bool startOnNetworkSpawn;

    [SerializeField] private bool logMusicEvents = true;

    private readonly NetworkVariable<MusicSyncState> syncedState =
        new NetworkVariable<MusicSyncState>(
            default,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Server
        );

    private int loadedTrackIndex = -1;
    private bool localAudioPlaying;
    private bool hasReportedPlaybackState;
    private bool lastReportedPlaybackState;

    /// <summary>
    /// Raised locally on each client when the synchronized music changes
    /// between playing and paused.
    /// </summary>
    public event Action<bool> PlaybackChanged;

    public bool IsRoundMusicActive => syncedState.Value.isActive;
    public int CurrentTrackIndex => syncedState.Value.trackIndex;
    public float MusicVolume => musicVolume;

    public bool IsMusicPlaying
    {
        get
        {
            if (!syncedState.Value.isActive)
                return false;

            EvaluateTimeline(syncedState.Value, GetServerTime(), out bool playing, out _);
            return playing;
        }
    }

    public bool IsMusicPaused => IsRoundMusicActive && !IsMusicPlaying;

    private void Awake()
    {
        if (musicSource == null)
            musicSource = GetComponent<AudioSource>();

        ConfigureAudioSource();
    }

    private void ConfigureAudioSource()
    {
        if (musicSource == null)
            return;

        musicSource.playOnAwake = false;
        musicSource.loop = loopSelectedTrack;
        musicSource.spatialBlend = 0f;
        musicSource.dopplerLevel = 0f;
        musicSource.volume = musicVolume;
    }

    public override void OnNetworkSpawn()
    {
        ConfigureAudioSource();

        syncedState.OnValueChanged += OnMusicStateChanged;
        ApplyMusicState(syncedState.Value, true);

        if (IsServer && startOnNetworkSpawn)
            StartRoundMusic();
    }

    private void Update()
    {
        if (!IsSpawned || musicSource == null)
            return;

        // Only the Host decides when the next random phase begins.
        if (IsServer)
            AdvanceMusicSchedule();

        // Every client follows the same schedule using NGO's synchronized
        // server clock.
        UpdateLocalPlayback();
    }

    /// <summary>
    /// Starts a new round. Call this from the Host's round/game manager.
    /// A random valid track is selected on the Host and synchronized to everyone.
    /// </summary>
    public void StartRoundMusic()
    {
        if (!IsServer)
        {
            Debug.LogWarning("[MusicManager] Only the Host/Server can start round music.", this);
            return;
        }

        if (musicTracks == null || musicTracks.Count == 0)
        {
            Debug.LogError("[MusicManager] Add at least one AudioClip to Music Tracks.", this);
            return;
        }

        List<int> validTrackIndexes = new List<int>();

        for (int i = 0; i < musicTracks.Count; i++)
        {
            if (musicTracks[i] != null)
                validTrackIndexes.Add(i);
        }

        if (validTrackIndexes.Count == 0)
        {
            Debug.LogError("[MusicManager] All music track slots are empty.", this);
            return;
        }

        int selectedPosition = UnityEngine.Random.Range(0, validTrackIndexes.Count);
        int selectedTrackIndex = validTrackIndexes[selectedPosition];

        double now = GetServerTime();

        float playDuration = GetRandomDuration(
            minimumPlaySeconds,
            maximumPlaySeconds
        );

        float pauseDuration = GetRandomDuration(
            minimumPauseSeconds,
            maximumPauseSeconds
        );

        MusicSyncState newState = new MusicSyncState
        {
            isActive = true,
            trackIndex = selectedTrackIndex,
            phase = PlayingPhase,
            phaseStartServerTime = now,
            phaseEndServerTime = now + playDuration,
            nextPhaseEndServerTime = now + playDuration + pauseDuration,
            trackPositionSeconds = 0f,
            sequence = syncedState.Value.sequence + 1
        };

        syncedState.Value = newState;
        ApplyMusicState(newState, true);

        if (logMusicEvents)
            Debug.Log($"[MusicManager] Started round with track: {musicTracks[selectedTrackIndex].name}", this);
    }

    /// <summary>
    /// Stops round music on every client. Call this when the round ends.
    /// </summary>
    public void StopRoundMusic()
    {
        if (!IsServer)
        {
            Debug.LogWarning("[MusicManager] Only the Host/Server can stop round music.", this);
            return;
        }

        MusicSyncState stoppedState = syncedState.Value;
        stoppedState.isActive = false;
        stoppedState.trackIndex = -1;
        stoppedState.sequence++;

        syncedState.Value = stoppedState;
        ApplyMusicState(stoppedState, true);

        if (logMusicEvents)
            Debug.Log("[MusicManager] Round music stopped.", this);
    }

    /// <summary>
    /// Can be called by a settings menu on each client.
    /// It changes only that client's local music volume.
    /// </summary>
    public void SetMusicVolume(float value)
    {
        musicVolume = Mathf.Clamp01(value);

        if (musicSource != null)
            musicSource.volume = musicVolume;
    }

    [ContextMenu("Start Round Music (Host Only, Play Mode)")]
    private void StartRoundMusicFromInspector()
    {
        if (Application.isPlaying)
            StartRoundMusic();
    }

    [ContextMenu("Stop Round Music (Host Only, Play Mode)")]
    private void StopRoundMusicFromInspector()
    {
        if (Application.isPlaying)
            StopRoundMusic();
    }

    private void AdvanceMusicSchedule()
    {
        MusicSyncState current = syncedState.Value;

        if (!current.isActive)
            return;

        if (GetServerTime() < current.phaseEndServerTime)
            return;

        MusicSyncState next = current;
        next.sequence++;

        if (current.phase == PlayingPhase)
        {
            // Music has reached its scheduled stop. Freeze the song position.
            next.phase = PausedPhase;
            next.trackPositionSeconds += (float)(
                current.phaseEndServerTime - current.phaseStartServerTime
            );

            next.phaseStartServerTime = current.phaseEndServerTime;
            next.phaseEndServerTime = current.nextPhaseEndServerTime;

            float nextPlayDuration = GetRandomDuration(
                minimumPlaySeconds,
                maximumPlaySeconds
            );

            next.nextPhaseEndServerTime =
                next.phaseEndServerTime + nextPlayDuration;

            if (logMusicEvents)
                Debug.Log("[MusicManager] Music paused.", this);
        }
        else
        {
            // Pause is over. Resume the same song from its saved position.
            next.phase = PlayingPhase;
            next.phaseStartServerTime = current.phaseEndServerTime;
            next.phaseEndServerTime = current.nextPhaseEndServerTime;

            float nextPauseDuration = GetRandomDuration(
                minimumPauseSeconds,
                maximumPauseSeconds
            );

            next.nextPhaseEndServerTime =
                next.phaseEndServerTime + nextPauseDuration;

            if (logMusicEvents)
                Debug.Log("[MusicManager] Music resumed.", this);
        }

        syncedState.Value = next;
        ApplyMusicState(next, true);
    }

    private void OnMusicStateChanged(
        MusicSyncState previousState,
        MusicSyncState newState)
    {
        ApplyMusicState(newState, true);
    }

    private void ApplyMusicState(MusicSyncState state, bool forceSync)
    {
        if (musicSource == null)
            return;

        musicSource.volume = musicVolume;

        if (!state.isActive)
        {
            musicSource.Stop();
            localAudioPlaying = false;
            loadedTrackIndex = -1;
            ReportPlaybackState(false);
            return;
        }

        if (state.trackIndex < 0 ||
            state.trackIndex >= musicTracks.Count ||
            musicTracks[state.trackIndex] == null)
        {
            musicSource.Stop();
            localAudioPlaying = false;

            Debug.LogError(
                "[MusicManager] The selected track is missing. " +
                "Every player must have the same music list in the same order.",
                this
            );

            return;
        }

        bool trackChanged = loadedTrackIndex != state.trackIndex;

        if (trackChanged)
        {
            musicSource.Stop();
            musicSource.clip = musicTracks[state.trackIndex];
            musicSource.loop = loopSelectedTrack;
            loadedTrackIndex = state.trackIndex;
            localAudioPlaying = false;
        }

        UpdateLocalPlayback(forceSync || trackChanged);
    }

    private void UpdateLocalPlayback(bool forceSync = false)
    {
        MusicSyncState state = syncedState.Value;

        if (!state.isActive || musicSource == null || musicSource.clip == null)
        {
            ReportPlaybackState(false);
            return;
        }

        EvaluateTimeline(
            state,
            GetServerTime(),
            out bool shouldPlay,
            out float expectedTrackPosition
        );

        float clipLength = musicSource.clip.length;

        if (clipLength > 0.01f)
            expectedTrackPosition = Mathf.Repeat(expectedTrackPosition, clipLength);
        else
            expectedTrackPosition = 0f;

        if (forceSync)
        {
            musicSource.Stop();
            musicSource.time = expectedTrackPosition;
            localAudioPlaying = false;
        }

        if (shouldPlay && !localAudioPlaying)
        {
            musicSource.time = expectedTrackPosition;
            musicSource.Play();
            localAudioPlaying = true;
        }
        else if (!shouldPlay && localAudioPlaying)
        {
            musicSource.time = expectedTrackPosition;
            musicSource.Pause();
            localAudioPlaying = false;
        }

        ReportPlaybackState(shouldPlay);
    }

    private void EvaluateTimeline(
        MusicSyncState state,
        double serverTime,
        out bool shouldPlay,
        out float expectedTrackPosition)
    {
        if (state.phase == PlayingPhase)
        {
            double playDuration = Math.Max(
                0d,
                state.phaseEndServerTime - state.phaseStartServerTime
            );

            if (serverTime < state.phaseEndServerTime)
            {
                shouldPlay = true;
                expectedTrackPosition = state.trackPositionSeconds
                    + (float)(serverTime - state.phaseStartServerTime);
            }
            else if (serverTime < state.nextPhaseEndServerTime)
            {
                shouldPlay = false;
                expectedTrackPosition = state.trackPositionSeconds
                    + (float)playDuration;
            }
            else
            {
                // Fallback if a network update is delayed.
                shouldPlay = true;
                expectedTrackPosition = state.trackPositionSeconds
                    + (float)playDuration
                    + (float)(serverTime - state.nextPhaseEndServerTime);
            }
        }
        else
        {
            double nextPlayDuration = Math.Max(
                0d,
                state.nextPhaseEndServerTime - state.phaseEndServerTime
            );

            if (serverTime < state.phaseEndServerTime)
            {
                shouldPlay = false;
                expectedTrackPosition = state.trackPositionSeconds;
            }
            else if (serverTime < state.nextPhaseEndServerTime)
            {
                shouldPlay = true;
                expectedTrackPosition = state.trackPositionSeconds
                    + (float)(serverTime - state.phaseEndServerTime);
            }
            else
            {
                // Fallback if the next server update is delayed.
                shouldPlay = false;
                expectedTrackPosition = state.trackPositionSeconds
                    + (float)nextPlayDuration;
            }
        }
    }

    private void ReportPlaybackState(bool isPlaying)
    {
        if (!hasReportedPlaybackState || lastReportedPlaybackState != isPlaying)
        {
            hasReportedPlaybackState = true;
            lastReportedPlaybackState = isPlaying;
            PlaybackChanged?.Invoke(isPlaying);
        }
    }

    private float GetRandomDuration(float minimum, float maximum)
    {
        float safeMinimum = Mathf.Max(0.25f, Mathf.Min(minimum, maximum));
        float safeMaximum = Mathf.Max(safeMinimum, Mathf.Max(minimum, maximum));

        return UnityEngine.Random.Range(safeMinimum, safeMaximum);
    }

    private double GetServerTime()
    {
        return NetworkManager.ServerTime.Time;
    }

    public override void OnNetworkDespawn()
    {
        syncedState.OnValueChanged -= OnMusicStateChanged;

        if (musicSource != null)
        {
            musicSource.Stop();
            localAudioPlaying = false;
        }

        hasReportedPlaybackState = false;
    }

    private void OnValidate()
    {
        minimumPlaySeconds = Mathf.Max(0.5f, minimumPlaySeconds);
        maximumPlaySeconds = Mathf.Max(minimumPlaySeconds, maximumPlaySeconds);

        minimumPauseSeconds = Mathf.Max(0.25f, minimumPauseSeconds);
        maximumPauseSeconds = Mathf.Max(minimumPauseSeconds, maximumPauseSeconds);

        musicVolume = Mathf.Clamp01(musicVolume);
    }
}