using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TMPro;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Events;
using UnityEngine.UI;

#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

/// <summary>
/// Controls the existing PlayersVoicePanel objects shown in the Inspector screenshot.
/// Attach this component to an always-active object (for example, the Canvas root),
/// not to PlayersVoicePanel itself, because this script listens for the held scoreboard key.
/// </summary>
[DisallowMultipleComponent]
public class PlayersVoicePanelController : MonoBehaviour
{
    [Serializable]
    public class PlayerRow
    {
        public TMP_Text nameText;
        public Image colorImage;
        public TMP_Text pingText;
        public Toggle muteToggle;
    }

    [Header("Panels")]
    [SerializeField] private GameObject playersVoicePanel;
    [SerializeField] private GameObject abandonPanel;

    [Header("Microphone")]
    [SerializeField] private TMP_Dropdown microphoneDropdown;
    [SerializeField] private Slider microphoneGainSlider;

    [Header("Player Rows (Player 1 to Player 4)")]
    [SerializeField] private PlayerRow[] playerRows = new PlayerRow[4];

    [Header("Voice Volume Sliders (Player 2 to Player 4)")]
    [SerializeField] private Slider[] otherPlayerVolumeSliders = new Slider[3];

    [Header("Abandon Match")]
    [SerializeField] private Button abandonButton;
    [SerializeField] private Button yesButton;
    [SerializeField] private Button noButton;

    [Header("Managers")]
    [SerializeField] private VivoxVoiceManager voiceManager;
    [SerializeField] private DirectNGOManager directManager;
    [SerializeField] private RelayNGOManager relayManager;
    [SerializeField] private MainMenuUI mainMenuUI;

    private readonly List<PlayerNetwork> currentPlayers = new List<PlayerNetwork>();
    private readonly ulong[] boundOwnerIds = { ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue };
    private readonly string[] boundVivoxIds = new string[4];

    private readonly UnityAction<bool>[] muteToggleListeners = new UnityAction<bool>[4];
    private readonly UnityAction<float>[] volumeSliderListeners = new UnityAction<float>[3];

    private PlayerNetwork localPlayer;
    private bool scoreboardVisible;
    private bool abandonRequestRunning;
    private float nextRosterRefreshTime;

    private void Awake()
    {
        if (voiceManager == null)
            voiceManager = FindObjectOfType<VivoxVoiceManager>();

        if (directManager == null)
            directManager = FindObjectOfType<DirectNGOManager>();

        if (relayManager == null)
            relayManager = FindObjectOfType<RelayNGOManager>();

        if (mainMenuUI == null)
            mainMenuUI = FindObjectOfType<MainMenuUI>();

        if (playersVoicePanel != null)
            playersVoicePanel.SetActive(false);

        if (abandonPanel != null)
            abandonPanel.SetActive(false);

        ConfigureSlider(microphoneGainSlider);

        if (otherPlayerVolumeSliders != null)
        {
            for (int i = 0; i < otherPlayerVolumeSliders.Length; i++)
            {
                ConfigureSlider(otherPlayerVolumeSliders[i]);
                int rowIndex = i + 1;
                if (otherPlayerVolumeSliders[i] != null)
                {
                    volumeSliderListeners[i] =
                        value => OnOtherPlayerVolumeChanged(rowIndex, value);
                    otherPlayerVolumeSliders[i].onValueChanged.AddListener(
                        volumeSliderListeners[i]
                    );
                }
            }
        }

        if (playerRows != null)
        {
            for (int i = 0; i < playerRows.Length; i++)
            {
                if (playerRows[i] == null || playerRows[i].muteToggle == null)
                    continue;

                int rowIndex = i;
                muteToggleListeners[i] = muted => OnPlayerMuteChanged(rowIndex, muted);
                playerRows[i].muteToggle.onValueChanged.AddListener(
                    muteToggleListeners[i]
                );
            }
        }

        if (microphoneGainSlider != null)
            microphoneGainSlider.onValueChanged.AddListener(OnMicrophoneGainChanged);

        if (microphoneDropdown != null)
            microphoneDropdown.onValueChanged.AddListener(OnMicrophoneSelected);

        if (abandonButton != null)
            abandonButton.onClick.AddListener(OpenAbandonConfirmation);

        if (yesButton != null)
            yesButton.onClick.AddListener(ConfirmAbandonMatch);

        if (noButton != null)
            noButton.onClick.AddListener(CancelAbandonMatch);
    }

    private void OnEnable()
    {
        PlayerNetwork.LocalPlayerSpawned += OnLocalPlayerSpawned;
        PlayerNetwork.LocalPlayerDespawned += OnLocalPlayerDespawned;
        PlayerNetwork.PlayerPresentationChanged += OnPlayerPresentationChanged;

        if (voiceManager != null)
        {
            voiceManager.ParticipantsChanged += RefreshRoster;
            voiceManager.InputDevicesChanged += RefreshMicrophoneDropdown;
            voiceManager.VoiceConnectionChanged += RefreshVoicePanelState;
        }

        FindLocalPlayer();
    }

    private void OnDisable()
    {
        PlayerNetwork.LocalPlayerSpawned -= OnLocalPlayerSpawned;
        PlayerNetwork.LocalPlayerDespawned -= OnLocalPlayerDespawned;
        PlayerNetwork.PlayerPresentationChanged -= OnPlayerPresentationChanged;

        if (voiceManager != null)
        {
            voiceManager.ParticipantsChanged -= RefreshRoster;
            voiceManager.InputDevicesChanged -= RefreshMicrophoneDropdown;
            voiceManager.VoiceConnectionChanged -= RefreshVoicePanelState;
        }

        if (scoreboardVisible)
            CloseScoreboard(localPlayer != null && localPlayer.IsSpawned);
    }

    private void OnDestroy()
    {
        if (microphoneGainSlider != null)
            microphoneGainSlider.onValueChanged.RemoveListener(OnMicrophoneGainChanged);

        if (microphoneDropdown != null)
            microphoneDropdown.onValueChanged.RemoveListener(OnMicrophoneSelected);

        if (abandonButton != null)
            abandonButton.onClick.RemoveListener(OpenAbandonConfirmation);

        if (yesButton != null)
            yesButton.onClick.RemoveListener(ConfirmAbandonMatch);

        if (noButton != null)
            noButton.onClick.RemoveListener(CancelAbandonMatch);

        if (otherPlayerVolumeSliders != null)
        {
            for (int i = 0; i < otherPlayerVolumeSliders.Length; i++)
            {
                if (otherPlayerVolumeSliders[i] != null &&
                    volumeSliderListeners[i] != null)
                {
                    otherPlayerVolumeSliders[i].onValueChanged.RemoveListener(
                        volumeSliderListeners[i]
                    );
                }
            }
        }

        if (playerRows != null)
        {
            for (int i = 0; i < playerRows.Length; i++)
            {
                if (playerRows[i] == null || playerRows[i].muteToggle == null)
                    continue;

                if (muteToggleListeners[i] != null)
                    playerRows[i].muteToggle.onValueChanged.RemoveListener(
                        muteToggleListeners[i]
                    );
            }
        }
    }

    private void Update()
    {
        if (localPlayer == null || !localPlayer.IsSpawned)
            FindLocalPlayer();

        bool held = IsScoreboardButtonHeld();

        if (held && !scoreboardVisible)
            OpenScoreboard();
        else if (!held && scoreboardVisible)
            CloseScoreboard(true);

        if (scoreboardVisible && Time.unscaledTime >= nextRosterRefreshTime)
        {
            nextRosterRefreshTime = Time.unscaledTime + 0.25f;
            RefreshRoster();
        }
    }

    private bool IsScoreboardButtonHeld()
    {
        bool held = false;

#if ENABLE_INPUT_SYSTEM
        Keyboard keyboard = Keyboard.current;
        if (keyboard != null && keyboard.tabKey.isPressed)
            held = true;

        // Gamepad Select is the View/Back/Share button on common Xbox/PlayStation pads.
        foreach (Gamepad gamepad in Gamepad.all)
        {
            if (gamepad != null && gamepad.added && gamepad.selectButton.isPressed)
            {
                held = true;
                break;
            }
        }
#endif

#if ENABLE_LEGACY_INPUT_MANAGER
        held |= Input.GetKey(KeyCode.Tab);
        held |= Input.GetKey(KeyCode.JoystickButton6);
#endif

        return held;
    }

    private void FindLocalPlayer()
    {
        PlayerNetwork[] players = FindObjectsOfType<PlayerNetwork>();
        foreach (PlayerNetwork player in players)
        {
            if (player != null && player.IsOwner && player.IsSpawned)
            {
                localPlayer = player;
                return;
            }
        }
    }

    private void OnLocalPlayerSpawned(PlayerNetwork player)
    {
        if (player != null && player.IsOwner)
            localPlayer = player;
    }

    private void OnLocalPlayerDespawned(PlayerNetwork player)
    {
        if (player != null && player == localPlayer)
        {
            localPlayer = null;
            CloseScoreboard(false);
        }
    }

    private void OnPlayerPresentationChanged(PlayerNetwork player)
    {
        if (scoreboardVisible)
            RefreshRoster();
    }

    private void OpenScoreboard()
    {
        if (localPlayer == null || !localPlayer.IsSpawned ||
            NetworkManager.Singleton == null || !NetworkManager.Singleton.IsListening)
            return;

        scoreboardVisible = true;

        if (playersVoicePanel != null)
            playersVoicePanel.SetActive(true);

        if (abandonPanel != null)
            abandonPanel.SetActive(false);

        localPlayer.SetGameplayInputEnabled(false);

        if (EventSystem.current != null)
        {
            GameObject firstSelection = microphoneDropdown != null
                ? microphoneDropdown.gameObject
                : abandonButton != null ? abandonButton.gameObject : null;

            EventSystem.current.SetSelectedGameObject(firstSelection);
        }

        RefreshVoiceControls();
        RefreshMicrophoneDropdown();
        RefreshRoster();
    }

    private void CloseScoreboard(bool restoreGameplayInput)
    {
        scoreboardVisible = false;

        if (playersVoicePanel != null)
            playersVoicePanel.SetActive(false);

        if (abandonPanel != null)
            abandonPanel.SetActive(false);

        if (EventSystem.current != null)
            EventSystem.current.SetSelectedGameObject(null);

        if (restoreGameplayInput && localPlayer != null && localPlayer.IsSpawned)
            localPlayer.SetGameplayInputEnabled(true);
        else if (localPlayer == null)
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }
    }

    private static void ConfigureSlider(Slider slider)
    {
        if (slider == null)
            return;

        slider.minValue = 0f;
        slider.maxValue = 100f;
        slider.wholeNumbers = true;
    }

    private void RefreshVoicePanelState()
    {
        RefreshVoiceControls();
        RefreshMicrophoneDropdown();
    }

    private void RefreshVoiceControls()
    {
        bool ready = voiceManager != null && voiceManager.IsLoggedIn &&
                     voiceManager.IsInMatchVoiceChannel;

        if (microphoneGainSlider != null)
        {
            microphoneGainSlider.interactable = ready;
            if (ready)
                microphoneGainSlider.SetValueWithoutNotify(voiceManager.InputVolumeSliderValue);
        }

        if (microphoneDropdown != null)
            microphoneDropdown.interactable = ready && voiceManager.InputDeviceCount > 0;
    }

    private void RefreshMicrophoneDropdown()
    {
        if (microphoneDropdown == null)
            return;

        microphoneDropdown.onValueChanged.RemoveListener(OnMicrophoneSelected);
        microphoneDropdown.ClearOptions();

        if (voiceManager == null)
        {
            microphoneDropdown.AddOptions(new List<string> { "Vivox manager missing" });
            microphoneDropdown.interactable = false;
        }
        else if (!voiceManager.IsLoggedIn)
        {
            string diagnostic = !string.IsNullOrWhiteSpace(voiceManager.LastErrorSummary)
                ? "Vivox error: " + voiceManager.LastErrorSummary
                : voiceManager.StatusMessage;

            if (string.IsNullOrWhiteSpace(diagnostic))
                diagnostic = "Vivox is not logged in";

            // Keep the option compact; the complete exception is written to the Console.
            if (diagnostic.Length > 90)
                diagnostic = diagnostic.Substring(0, 87) + "...";

            microphoneDropdown.AddOptions(new List<string> { diagnostic });
            microphoneDropdown.interactable = false;
        }
        else if (voiceManager.InputDeviceCount == 0)
        {
            microphoneDropdown.AddOptions(new List<string> { "No microphone returned by Vivox" });
            microphoneDropdown.interactable = false;
        }
        else
        {
            List<string> names = new List<string>();
            for (int i = 0; i < voiceManager.InputDeviceCount; i++)
                names.Add(voiceManager.GetInputDeviceName(i));

            microphoneDropdown.AddOptions(names);

            int activeIndex = voiceManager.GetActiveInputDeviceIndex();
            microphoneDropdown.SetValueWithoutNotify(
                activeIndex >= 0 ? activeIndex : 0
            );

            microphoneDropdown.interactable = true;
        }

        microphoneDropdown.RefreshShownValue();
        microphoneDropdown.onValueChanged.AddListener(OnMicrophoneSelected);
        RefreshVoiceControls();
    }

    private async void OnMicrophoneSelected(int index)
    {
        if (voiceManager == null)
            return;

        try
        {
            await voiceManager.SelectInputDeviceAsync(index);
        }
        catch (Exception exception)
        {
            Debug.LogError("[PlayersVoicePanel] Could not select microphone: " + exception);
        }
    }

    private void OnMicrophoneGainChanged(float value)
    {
        if (voiceManager != null)
            voiceManager.SetMicrophoneVolume(value);
    }

    private void RefreshRoster()
    {
        if (playerRows == null || playerRows.Length == 0)
            return;

        currentPlayers.Clear();

        PlayerNetwork[] foundPlayers = FindObjectsOfType<PlayerNetwork>();
        foreach (PlayerNetwork player in foundPlayers)
        {
            if (player != null && player.IsSpawned)
                currentPlayers.Add(player);
        }

        currentPlayers.Sort((left, right) =>
        {
            if (left.IsHostPlayer != right.IsHostPlayer)
                return left.IsHostPlayer ? -1 : 1;

            return left.OwnerClientId.CompareTo(right.OwnerClientId);
        });

        for (int rowIndex = 0; rowIndex < playerRows.Length; rowIndex++)
        {
            PlayerRow row = playerRows[rowIndex];
            if (row == null)
                continue;

            if (rowIndex >= currentPlayers.Count)
            {
                ClearPlayerRow(rowIndex, row);
                continue;
            }

            PlayerNetwork player = currentPlayers[rowIndex];
            string playerName = string.IsNullOrWhiteSpace(player.PlayerDisplayName)
                ? "Player " + (rowIndex + 1)
                : player.PlayerDisplayName;

            if (player.IsHostPlayer)
                playerName += " (Host)";

            if (row.nameText != null)
                row.nameText.text = playerName;

            if (row.colorImage != null)
                row.colorImage.color = player.PlayerColor;

            RefreshPing(row.pingText, player.PingMilliseconds);

            bool hasVoiceManager = voiceManager != null &&
                                   voiceManager.IsLoggedIn &&
                                   voiceManager.IsInMatchVoiceChannel;

            bool participantExists = hasVoiceManager &&
                                     voiceManager.GetParticipant(player) != null;

            bool participantIsSelf = participantExists &&
                                     voiceManager.IsParticipantSelf(player);

            if (row.muteToggle != null)
            {
                row.muteToggle.interactable = participantExists;

                bool muted = participantExists &&
                             voiceManager.IsParticipantMuted(player);

                row.muteToggle.SetIsOnWithoutNotify(muted);
            }

            if (rowIndex > 0)
                RefreshRemoteVolumeSlider(rowIndex, player, participantExists, participantIsSelf);
        }
    }

    private void RefreshRemoteVolumeSlider(
        int rowIndex,
        PlayerNetwork player,
        bool participantExists,
        bool participantIsSelf)
    {
        int sliderIndex = rowIndex - 1;
        if (otherPlayerVolumeSliders == null ||
            sliderIndex < 0 ||
            sliderIndex >= otherPlayerVolumeSliders.Length)
            return;

        Slider slider = otherPlayerVolumeSliders[sliderIndex];
        if (slider == null)
            return;

        slider.interactable = participantExists && !participantIsSelf;

        string participantId = player.VivoxPlayerId;
        bool playerChanged = boundOwnerIds[rowIndex] != player.OwnerClientId ||
                             boundVivoxIds[rowIndex] != participantId;

        if (playerChanged)
        {
            boundOwnerIds[rowIndex] = player.OwnerClientId;
            boundVivoxIds[rowIndex] = participantId;

            if (participantExists && !participantIsSelf && voiceManager != null)
                slider.SetValueWithoutNotify(voiceManager.GetParticipantVolumeSliderValue(player));
            else
                slider.SetValueWithoutNotify(50f);
        }
    }

    private void ClearPlayerRow(int rowIndex, PlayerRow row)
    {
        if (row.nameText != null)
            row.nameText.text = string.Empty;

        if (row.colorImage != null)
            row.colorImage.color = Color.white;

        if (row.pingText != null)
        {
            row.pingText.text = string.Empty;
            row.pingText.color = Color.white;
        }

        if (row.muteToggle != null)
        {
            row.muteToggle.SetIsOnWithoutNotify(false);
            row.muteToggle.interactable = false;
        }

        if (rowIndex > 0)
        {
            int sliderIndex = rowIndex - 1;
            if (otherPlayerVolumeSliders != null &&
                sliderIndex >= 0 &&
                sliderIndex < otherPlayerVolumeSliders.Length &&
                otherPlayerVolumeSliders[sliderIndex] != null)
            {
                otherPlayerVolumeSliders[sliderIndex].SetValueWithoutNotify(50f);
                otherPlayerVolumeSliders[sliderIndex].interactable = false;
            }
        }

        if (rowIndex < boundOwnerIds.Length)
        {
            boundOwnerIds[rowIndex] = ulong.MaxValue;
            boundVivoxIds[rowIndex] = null;
        }
    }

    private static void RefreshPing(TMP_Text pingText, int pingMilliseconds)
    {
        if (pingText == null)
            return;

        if (pingMilliseconds < 0)
        {
            pingText.text = "--";
            pingText.color = Color.gray;
            return;
        }

        pingText.text = pingMilliseconds + "ms";

        if (pingMilliseconds <= 100)
            pingText.color = new Color(0.20f, 0.85f, 0.30f);
        else if (pingMilliseconds <= 250)
            pingText.color = new Color(1f, 0.78f, 0.12f);
        else
            pingText.color = new Color(1f, 0.22f, 0.20f);
    }

    private void OnPlayerMuteChanged(int rowIndex, bool muted)
    {
        if (voiceManager == null ||
            rowIndex < 0 ||
            rowIndex >= currentPlayers.Count)
            return;

        voiceManager.SetParticipantMuted(currentPlayers[rowIndex], muted);
    }

    private void OnOtherPlayerVolumeChanged(int rowIndex, float value)
    {
        if (voiceManager == null ||
            rowIndex <= 0 ||
            rowIndex >= currentPlayers.Count)
            return;

        voiceManager.SetParticipantVolume(currentPlayers[rowIndex], value);
    }

    private void OpenAbandonConfirmation()
    {
        if (abandonPanel != null)
            abandonPanel.SetActive(true);

        if (EventSystem.current != null && yesButton != null)
            EventSystem.current.SetSelectedGameObject(noButton != null
                ? noButton.gameObject
                : yesButton.gameObject);
    }

    private void CancelAbandonMatch()
    {
        if (abandonPanel != null)
            abandonPanel.SetActive(false);

        if (EventSystem.current != null && abandonButton != null)
            EventSystem.current.SetSelectedGameObject(abandonButton.gameObject);
    }

    private async void ConfirmAbandonMatch()
    {
        if (abandonRequestRunning)
            return;

        abandonRequestRunning = true;

        if (yesButton != null)
            yesButton.interactable = false;

        try
        {
            // Voice shutdown is best-effort. A Vivox network error must never
            // prevent the player from leaving the gameplay session.
            if (voiceManager != null)
            {
                try
                {
                    await voiceManager.LeaveMatchVoiceAsync();
                }
                catch (Exception voiceException)
                {
                    Debug.LogWarning(
                        "[PlayersVoicePanel] Could not leave Vivox cleanly: " +
                        voiceException.Message
                    );
                }
            }

            // Only the manager currently owning a session performs a shutdown.
            if (directManager != null)
                directManager.Disconnect();

            if (relayManager != null)
                relayManager.Disconnect();

            CloseScoreboard(false);

            if (mainMenuUI != null)
                mainMenuUI.ShowMainMenu();

            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }
        catch (Exception exception)
        {
            Debug.LogError("[PlayersVoicePanel] Error while abandoning match: " + exception);
        }
        finally
        {
            abandonRequestRunning = false;

            if (yesButton != null)
                yesButton.interactable = true;
        }
    }
}
