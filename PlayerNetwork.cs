using System;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
#endif

[RequireComponent(typeof(CharacterController))]
[RequireComponent(typeof(NetworkObject))]
public class PlayerNetwork : NetworkBehaviour
{
    public static Camera LocalPlayerCamera { get; private set; }

    public static event Action<PlayerNetwork> LocalPlayerSpawned;
    public static event Action<PlayerNetwork> LocalPlayerDespawned;

    [Header("Movement")]
    [Min(0.1f)] public float MoveSpeed = 4f;
    [Min(0.1f)] public float SprintSpeed = 7f;
    [Min(0.1f)] public float Gravity = 20f;

    [Header("Look")]
    public float MinYaw = -360f;
    public float MaxYaw = 360f;
    public float MinPitch = -80f;
    public float MaxPitch = 80f;
    [Min(0.01f)] public float LookSensitivity = 1f;

    [Header("Interaction")]
    [SerializeField] private KeyCode interactKey = KeyCode.E;
    [SerializeField] private float InteractionDistance = 3f;
    [SerializeField] private LayerMask interactableLayers = ~0;

    [Header("Push")]
    [SerializeField] private KeyCode pushKey = KeyCode.F;
    [SerializeField] private float PushRange = 2.2f;
    [SerializeField] private float PushStrength = 6f;
    [SerializeField] private float PushCooldown = 1.5f;
    [SerializeField, Range(-1f, 1f)] private float PushFacingThreshold = 0.25f;
    [SerializeField] private float PushDeceleration = 8f;

    [Header("Visuals")]
    [SerializeField] private Animator playerAnimator;
    [SerializeField] private PlayerNameTag playerNameTag;
    [SerializeField] private string danceIndexParameter = "DanceIndex";
    [SerializeField] private string movementSpeedParameter = "MoveSpeed";
    [SerializeField] private string danceActiveParameter = "DanceActive";
    [SerializeField] private string lobbyParameter = "InLobby";
    [SerializeField] private string punchTriggerParameter = "Punch";
    [SerializeField] private string pickupTriggerParameter = "PickUp";
    [SerializeField] private string interactTriggerParameter = "Interact";

    [Header("Camera Follow")]
    [Tooltip("How quickly the first-person camera follows small animated head-position changes.")]
    [SerializeField, Min(0.01f)] private float cameraFollowSmoothTime = 0.12f;
    [Tooltip("Maximum camera translation inherited from the animated head bone, in metres.")]
    [SerializeField, Min(0f)] private float maxHeadCameraOffset = 0.2f;
    [Header("Look Smoothing")]
    [Tooltip("Small interpolation time shared by mouse and controller look. Lower values feel more immediate.")]
    [SerializeField, Range(0.01f, 0.15f)] private float lookSmoothTime = 0.045f;
    [Tooltip("Scales raw Input System mouse pixels to match the old Input Manager mouse-axis feel.")]
    [SerializeField, Range(0.01f, 0.5f)] private float inputSystemMouseScale = 0.1f;

    [Header("Controller Look")]
    [Tooltip("Right-stick camera rotation rate in degrees per second.")]
    [SerializeField, Range(30f, 300f)] private float rightStickLookRate = 150f;
    [SerializeField, Range(0f, 0.4f)] private float gamepadLookDeadzone = 0.08f;

    [Header("Directional Locomotion")]
    [Tooltip("How quickly the visual body turns toward the movement direction. The camera/root stays facing the look direction.")]
    [SerializeField, Min(0.01f)] private float visualFacingSmoothTime = 0.12f;

    [Header("Head Look")]
    [Tooltip("Maximum additive head pitch used to make the character appear to look up or down.")]
    [SerializeField, Range(0f, 20f)] private float maxNeckTiltAngle = 14f;
    [Tooltip("Scales camera pitch before applying it to the neck. 0.45 gives a noticeable but restrained look-up/look-down gesture.")]
    [SerializeField, Range(0f, 1f)] private float neckTiltMultiplier = 0.45f;
    [SerializeField, Min(0.01f)] private float headTiltSmoothTime = 0.08f;
    [SerializeField, Min(0.01f)] private float headLookSyncInterval = 0.05f;

    [Header("Backward Walking")]
    [Tooltip("Optional override. When empty, the script searches the Animator Controller for a clip containing 'walk' in its name.")]
    [SerializeField] private AnimationClip backwardWalkClip;
    [SerializeField, Min(0.1f)] private float reverseWalkBlendSpeed = 8f;

    // Host-authoritative wallet balance. Clients can read it; only the Host can award money.
    private readonly NetworkVariable<int> moneyBalance = new NetworkVariable<int>(
        0,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    private float nextMoneyPickupAnimationTime;
    private bool warnedMissingPickupTrigger;

    private readonly NetworkVariable<int> danceSelection = new NetworkVariable<int>(
        0,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Owner
    );

    // The Host controls lobby/match state; every client applies the same Animator bool.
    private readonly NetworkVariable<bool> lobbyState = new NetworkVariable<bool>(
        false,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server
    );

    // The owner publishes the blend-tree value. Observers smooth this value
    // locally rather than estimating speed from networked transform snapshots.
    private readonly NetworkVariable<float> replicatedMovementParameter =
        new NetworkVariable<float>(
            0f,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Owner
        );

    private readonly NetworkVariable<bool> replicatedBackwardMovement =
        new NetworkVariable<bool>(
            false,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Owner
        );

    private readonly NetworkVariable<float> replicatedVisualFacingAngle =
        new NetworkVariable<float>(
            0f,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Owner
        );

    private readonly NetworkVariable<float> replicatedHeadLookPitch =
        new NetworkVariable<float>(
            0f,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Owner
        );

    private readonly NetworkVariable<FixedString64Bytes> networkPlayerName =
        new NetworkVariable<FixedString64Bytes>(
            default,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Owner
        );

    // Temporary lobby appearance: the server assigns a random color once and
    // replicates the packed RGB value to every connected player.
    private readonly NetworkVariable<uint> replicatedPlayerColor =
        new NetworkVariable<uint>(
            0u,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Server
        );

    // Shared channel identifier. The host generates it once for the match and
    // publishes the same value through every player's NetworkObject.
    private readonly NetworkVariable<FixedString128Bytes> matchVoiceChannelName =
        new NetworkVariable<FixedString128Bytes>(
            default,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Server
        );

    // Unity Authentication PlayerId is also the Vivox participant PlayerId.
    // The player owner publishes it so the local UI can match NGO rows to Vivox.
    private readonly NetworkVariable<FixedString64Bytes> networkVivoxPlayerId =
        new NetworkVariable<FixedString64Bytes>(
            default,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Owner
        );

    private static string serverMatchVoiceChannelName;

    // The server publishes the RTT it measures for each player so every client
    // sees the same ping value in the scoreboard.
    private readonly NetworkVariable<ushort> replicatedPingMilliseconds =
        new NetworkVariable<ushort>(
            ushort.MaxValue,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Server
        );

    private const float PingRefreshInterval = 0.5f;
    private float nextPingRefreshTime;

    private CharacterController movementController;
    private Camera playerCamera;
    private AudioListener playerAudioListener;

    private bool networkSpawnInitialized;
    private bool isControlling;
    private bool hasDanceParameter;
    private bool hasMovementSpeedParameter;
    private bool hasDanceActiveParameter;
    private bool hasLobbyParameter;
    private bool hasPunchTriggerParameter;
    private bool hasPickupTriggerParameter;
    private bool hasInteractTriggerParameter;

    private Transform headBone;
    private Transform neckBone;
    private Transform cameraPivot;
    private Vector3 baseCameraPivotLocalPosition;
    private Vector3 cameraHeadOffsetLocal;
    private Vector3 cameraPivotVelocity;
    private float localPlanarSpeed;
    private float remoteMovementParameter;
    private float remoteMovementParameterVelocity;
    private bool localMovingBackward;
    private bool wasMovingBackward;
    private float localVisualFacingTarget;
    private float localVisualFacingAngle;
    private float localVisualFacingVelocity;
    private float remoteVisualFacingAngle;
    private float remoteVisualFacingVelocity;
    private float nextHeadLookSyncTime;
    private float nextControllerLookDiagnosticTime;
    private float controllerLookDiagnosticEndTime;
    private float headTiltAngle;
    private float headTiltVelocity;
    private Transform modelFacingPivot;
    private Quaternion modelFacingBaseRotation;
    private float reverseWalkTime;
    private float reverseWalkLayerWeight;
    private PlayableGraph animationGraph;
    private AnimatorControllerPlayable animatorControllerPlayable;
    private AnimationLayerMixerPlayable animationLayerMixer;
    private AnimationClipPlayable reverseWalkPlayable;
    private bool hasReverseWalkPlayable;

    [Header("Remote Animation")]
    [SerializeField, Min(0.01f)] private float remoteAnimationSmoothTime = 0.12f;

    private float yaw;
    private float pitch;
    private float targetYaw;
    private float targetPitch;
    private float yawSmoothVelocity;
    private float pitchSmoothVelocity;
    private float verticalVelocity;
    private float nextLocalPushRequestTime;
    private float nextServerPushTime;

    private Vector3 pushVelocity;

    private int danceIndexHash;
    private int movementSpeedHash;
    private int danceActiveHash;
    private int lobbyHash;
    private int punchTriggerHash;
    private int pickupTriggerHash;
    private int interactTriggerHash;

    private const byte PunchAnimationAction = 3;

    public float MouseSensitivity => LookSensitivity;
    public string PlayerDisplayName => networkPlayerName.Value.ToString();
    public bool IsInLobby => lobbyState.Value;
    public Color32 PlayerColor => UnpackPlayerColor(replicatedPlayerColor.Value);
    public int PingMilliseconds =>
        replicatedPingMilliseconds.Value == ushort.MaxValue
            ? -1
            : replicatedPingMilliseconds.Value;
    public string MatchVoiceChannelName => matchVoiceChannelName.Value.ToString();
    public string VivoxPlayerId => networkVivoxPlayerId.Value.ToString();
    public bool IsHostPlayer => OwnerClientId == NetworkManager.ServerClientId;
    public int MoneyBalance => moneyBalance.Value;
    public bool IsRunning => !lobbyState.Value && replicatedMovementParameter.Value >= 0.9f;

    public event Action<int, int> MoneyBalanceChanged;

    public static event Action<PlayerNetwork> PlayerPresentationChanged;
    public static event Action<PlayerNetwork> LocalMatchVoiceChannelReady;

    public static void ResetServerMatchVoiceChannel()
    {
        serverMatchVoiceChannelName = null;
    }

    public override void OnNetworkSpawn()
    {
        movementController = GetComponent<CharacterController>();

        playerCamera = GetComponentInChildren<Camera>(true);
        playerAudioListener = GetComponentInChildren<AudioListener>(true);

        if (playerAnimator == null)
            playerAnimator = GetComponentInChildren<Animator>(true);

        if (playerNameTag == null)
            playerNameTag = GetComponentInChildren<PlayerNameTag>(true);

        yaw = transform.eulerAngles.y;
        pitch = 0f;
        targetYaw = yaw;
        targetPitch = pitch;
        yawSmoothVelocity = 0f;
        pitchSmoothVelocity = 0f;
        isControlling = IsOwner;

#if ENABLE_INPUT_SYSTEM
        if (IsOwner)
        {
            controllerLookDiagnosticEndTime = Time.unscaledTime + 12f;
            LogConnectedControllerDevices();
        }
#endif

#if !ENABLE_INPUT_SYSTEM
        Debug.LogWarning(
            "[PlayerNetwork] Unity Input System is not enabled in this build. " +
            "Analog gamepad sticks require the Input System package and ENABLE_INPUT_SYSTEM.",
            this
        );
#endif

        if (playerAnimator != null)
        {
            playerAnimator.enabled = true;
            playerAnimator.applyRootMotion = false;
            playerAnimator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            CacheAnimatorParameters();
            InitializeReverseWalkPlayable();
            CacheHeadBone();
        }
        else
        {
            Debug.LogError("[PlayerNetwork] No Animator was found on this player.", this);
        }

        PlayerFootGrounding footGrounding = GetComponent<PlayerFootGrounding>();
        if (footGrounding == null)
            footGrounding = gameObject.AddComponent<PlayerFootGrounding>();

        if (playerAnimator != null)
        {
            footGrounding.Initialize(playerAnimator);

            modelFacingPivot = footGrounding.Pivot != null
                ? footGrounding.Pivot
                : playerAnimator.transform;

            modelFacingBaseRotation = modelFacingPivot.localRotation;
        }

        remoteMovementParameter = replicatedMovementParameter.Value;
        remoteVisualFacingAngle = replicatedVisualFacingAngle.Value;
        headTiltAngle = 0f;

        SetupCameraRig();

        if (playerCamera != null)
        {
            playerCamera.enabled = IsOwner;
            if (IsOwner)
                LocalPlayerCamera = playerCamera;
        }

        if (playerAudioListener != null)
            playerAudioListener.enabled = IsOwner;

        danceSelection.OnValueChanged += OnDanceSelectionChanged;
        moneyBalance.OnValueChanged += OnMoneyBalanceChanged;
        networkPlayerName.OnValueChanged += OnPlayerNameChanged;
        lobbyState.OnValueChanged += OnLobbyStateChanged;
        replicatedPlayerColor.OnValueChanged += OnPlayerColorChanged;
        replicatedPingMilliseconds.OnValueChanged += OnPingChanged;
        matchVoiceChannelName.OnValueChanged += OnMatchVoiceChannelChanged;
        networkVivoxPlayerId.OnValueChanged += OnVivoxPlayerIdChanged;

        if (IsServer)
        {
            if (replicatedPlayerColor.Value == 0u)
                replicatedPlayerColor.Value = PackPlayerColor(CreateRandomPlayerColor());

            if (string.IsNullOrEmpty(serverMatchVoiceChannelName))
                serverMatchVoiceChannelName = "dance-match-" + Guid.NewGuid().ToString("N");

            matchVoiceChannelName.Value =
                new FixedString128Bytes(serverMatchVoiceChannelName);
        }

        ApplyDanceSelection(danceSelection.Value);
        ApplyLobbyState(lobbyState.Value);
        ApplyPlayerName(networkPlayerName.Value.ToString());

        if (playerNameTag != null)
            playerNameTag.SetVisible(!IsOwner);

        localPlanarSpeed = 0f;

        if (IsOwner)
        {
            if (string.IsNullOrWhiteSpace(PlayerDisplayName))
                SetPlayerName($"Player {OwnerClientId + 1}");

            ToggleControl();
            LocalPlayerSpawned?.Invoke(this);
        }

        networkSpawnInitialized = true;

        if (IsOwner && !string.IsNullOrEmpty(MatchVoiceChannelName))
            LocalMatchVoiceChannelReady?.Invoke(this);
    }

    private void Update()
    {
        if (IsOwner && isControlling)
            HandleOwnerInput();

        if (IsServer && IsSpawned && Time.unscaledTime >= nextPingRefreshTime)
            RefreshReplicatedPing();

        UpdateMovementAnimation();
        UpdateReverseWalkAnimation();
        UpdateVisualFacing();
        PublishHeadLookPitch();
    }

#if ENABLE_INPUT_SYSTEM
    private void LogConnectedControllerDevices()
    {
        Debug.Log(
            $"[PlayerNetwork] Input devices: {Gamepad.all.Count} Gamepad(s), " +
            $"{Joystick.all.Count} generic Joystick(s).",
            this
        );

        foreach (Gamepad gamepad in Gamepad.all)
        {
            Debug.Log(
                $"[PlayerNetwork] Gamepad detected: {gamepad.displayName} " +
                $"(layout: {gamepad.layout}, rightStick: {gamepad.rightStick.ReadValue()}).",
                this
            );
        }

        foreach (Joystick joystick in Joystick.all)
        {
            string controlList = string.Empty;

            foreach (InputControl control in joystick.allControls)
            {
                if (control is AxisControl || control is Vector2Control)
                    controlList += $"{control.name} [{control.path}] ({control.GetType().Name}), ";
            }

            Debug.Log(
                $"[PlayerNetwork] Generic Joystick detected: {joystick.displayName} " +
                $"(layout: {joystick.layout}). Axis controls: {controlList}",
                this
            );
        }
    }
#endif

    private struct PlayerInputFrame
    {
        public Vector2 move;
        public Vector2 mouseLook;
        public Vector2 gamepadLook;
        public bool sprint;
        public bool interactPressed;
        public bool pushPressed;
        public bool dance1Pressed;
        public bool dance2Pressed;
        public bool dance3Pressed;
    }

    private PlayerInputFrame ReadInputFrame()
    {
        PlayerInputFrame input = new PlayerInputFrame();

#if ENABLE_INPUT_SYSTEM
        Keyboard keyboard = Keyboard.current;
        if (keyboard != null)
        {
            float horizontal =
                (keyboard.dKey.isPressed || keyboard.rightArrowKey.isPressed ? 1f : 0f) -
                (keyboard.aKey.isPressed || keyboard.leftArrowKey.isPressed ? 1f : 0f);
            float vertical =
                (keyboard.wKey.isPressed || keyboard.upArrowKey.isPressed ? 1f : 0f) -
                (keyboard.sKey.isPressed || keyboard.downArrowKey.isPressed ? 1f : 0f);

            input.move = new Vector2(horizontal, vertical);
            input.sprint = keyboard.leftShiftKey.isPressed || keyboard.rightShiftKey.isPressed;
            input.interactPressed = WasPressed(keyboard, interactKey);
            input.pushPressed = WasPressed(keyboard, pushKey);
            input.dance1Pressed =
                keyboard.digit1Key.wasPressedThisFrame || keyboard.numpad1Key.wasPressedThisFrame;
            input.dance2Pressed =
                keyboard.digit2Key.wasPressedThisFrame || keyboard.numpad2Key.wasPressedThisFrame;
            input.dance3Pressed =
                keyboard.digit3Key.wasPressedThisFrame || keyboard.numpad3Key.wasPressedThisFrame;
        }

        Mouse mouse = Mouse.current;
        if (mouse != null)
        {
            // Input System reports raw mouse pixels. Scale them to approximate
            // the gentler default scaling previously provided by Input Manager.
            input.mouseLook = mouse.delta.ReadValue() * inputSystemMouseScale;
        }

        // Poll every connected Gamepad. Some PlayStation/Steam controller
        // layouts do not reliably become Gamepad.current when only the right
        // stick is touched, so choose the strongest stick values across devices.
        foreach (Gamepad gamepad in Gamepad.all)
        {
            if (gamepad == null || !gamepad.added || !gamepad.enabled)
                continue;

            Vector2 leftStick = ApplyStickDeadzone(gamepad.leftStick.ReadValue(), 0.12f);
            if (leftStick.sqrMagnitude > input.move.sqrMagnitude)
                input.move = leftStick;

            Vector2 rawRightStick = gamepad.rightStick.ReadValue();

            // Some remappers expose the physical right stick on raw HID axes
            // while the standard Gamepad rightStick remains at zero.
            if (rawRightStick.sqrMagnitude < 0.0001f)
                rawRightStick = ReadGenericDeviceLook(gamepad);

            Vector2 rightStick = ApplyStickDeadzone(
                rawRightStick,
                gamepadLookDeadzone
            );

            if (rightStick.sqrMagnitude > input.gamepadLook.sqrMagnitude)
                input.gamepadLook = rightStick;

            input.sprint |= gamepad.leftShoulder.isPressed || gamepad.leftStickButton.isPressed;

            // Xbox: A/B/X/Y. PlayStation: Cross/Circle/Square/Triangle.
            input.interactPressed |= gamepad.buttonSouth.wasPressedThisFrame;
            input.pushPressed |= gamepad.buttonEast.wasPressedThisFrame;
            input.dance1Pressed |= gamepad.buttonWest.wasPressedThisFrame;
            input.dance2Pressed |= gamepad.buttonNorth.wasPressedThisFrame;
            input.dance3Pressed |= gamepad.rightShoulder.wasPressedThisFrame;
        }
        // Generic HID controllers can be reported as Joystick instead of
        // Gamepad. Inspect their named controls for a secondary/right stick.
        foreach (Joystick joystick in Joystick.all)
        {
            if (joystick == null || !joystick.added || !joystick.enabled)
                continue;

            Vector2 genericRightStick = ReadGenericDeviceLook(joystick);
            genericRightStick = ApplyStickDeadzone(
                genericRightStick,
                gamepadLookDeadzone
            );

            if (genericRightStick.sqrMagnitude > input.gamepadLook.sqrMagnitude)
                input.gamepadLook = genericRightStick;
        }
#endif

#if ENABLE_LEGACY_INPUT_MANAGER
        Vector2 legacyMove = new Vector2(
            Input.GetAxisRaw("Horizontal"),
            Input.GetAxisRaw("Vertical")
        );
        if (legacyMove.sqrMagnitude > input.move.sqrMagnitude)
            input.move = legacyMove;

        Vector2 legacyMouse = new Vector2(
            Input.GetAxisRaw("Mouse X"),
            Input.GetAxisRaw("Mouse Y")
        );
        if (legacyMouse.sqrMagnitude > input.mouseLook.sqrMagnitude)
            input.mouseLook = legacyMouse;

        input.sprint |= Input.GetKey(KeyCode.LeftShift);
        input.interactPressed |= Input.GetKeyDown(interactKey);
        input.pushPressed |= Input.GetKeyDown(pushKey);
        input.dance1Pressed |= Input.GetKeyDown(KeyCode.Alpha1);
        input.dance2Pressed |= Input.GetKeyDown(KeyCode.Alpha2);
        input.dance3Pressed |= Input.GetKeyDown(KeyCode.Alpha3);

        // Basic legacy joystick button fallback. Full analog stick support is
        // provided by the Input System path above.
        input.interactPressed |= Input.GetKeyDown(KeyCode.JoystickButton0);
        input.pushPressed |= Input.GetKeyDown(KeyCode.JoystickButton1);
        input.dance1Pressed |= Input.GetKeyDown(KeyCode.JoystickButton2);
        input.dance2Pressed |= Input.GetKeyDown(KeyCode.JoystickButton3);
        input.dance3Pressed |= Input.GetKeyDown(KeyCode.JoystickButton5);
        input.sprint |= Input.GetKey(KeyCode.JoystickButton4);
#endif

        input.move = Vector2.ClampMagnitude(input.move, 1f);

#if ENABLE_INPUT_SYSTEM
        if (IsOwner &&
            Time.unscaledTime <= controllerLookDiagnosticEndTime &&
            Time.unscaledTime >= nextControllerLookDiagnosticTime)
        {
            nextControllerLookDiagnosticTime = Time.unscaledTime + 2f;

            string liveDevices = string.Empty;
            foreach (Gamepad connectedGamepad in Gamepad.all)
            {
                if (connectedGamepad == null || !connectedGamepad.added)
                    continue;

                Vector2 direct = connectedGamepad.rightStick.ReadValue();
                Vector2 fallback = ReadGenericDeviceLook(connectedGamepad);
                liveDevices +=
                    $"{connectedGamepad.displayName}: rightStick={direct}, rawFallback={fallback}, " +
                    $"axes={GetDeviceAxisDebugString(connectedGamepad)}; ";
            }

            foreach (Joystick connectedJoystick in Joystick.all)
            {
                if (connectedJoystick == null || !connectedJoystick.added)
                    continue;

                liveDevices +=
                    $"{connectedJoystick.displayName}: rawFallback={ReadGenericDeviceLook(connectedJoystick)}; ";
            }

            Debug.Log(
                $"[PlayerNetwork] Live controller look output={input.gamepadLook}. {liveDevices}",
                this
            );
        }
#endif

        return input;
    }

#if ENABLE_INPUT_SYSTEM
    private static Vector2 ReadGenericDeviceLook(InputDevice device)
    {
        if (device == null)
            return Vector2.zero;

        // First prefer explicitly named secondary-stick controls.
        foreach (InputControl control in device.allControls)
        {
            string controlName = control.name.ToLowerInvariant().Replace("_", "");
            string controlPath = control.path.ToLowerInvariant().Replace("_", "");

            if (!(control is Vector2Control vectorControl))
                continue;

            if (controlName.Contains("rightstick") ||
                controlName.Contains("rightthumbstick") ||
                controlPath.Contains("/rightstick") ||
                controlPath.Contains("/rightthumbstick") ||
                controlPath.Contains("/stick2"))
            {
                Vector2 namedStick = vectorControl.ReadValue();
                if (namedStick.sqrMagnitude > 0.0001f)
                    return namedStick;
            }
        }

        // Raw HID mappings often call the secondary stick RX/RY or expose
        // it as the third/fourth axes. Check common variants on Gamepad too.
        string[][] axisPairs =
        {
            new[] { "rx", "ry" },
            new[] { "rightx", "righty" },
            new[] { "rightstickx", "rightsticky" },
            new[] { "xrotation", "yrotation" },
            new[] { "rotationx", "rotationy" },
            new[] { "axis3", "axis4" },
            new[] { "axis 3", "axis 4" },
            new[] { "axis4", "axis5" },
            new[] { "axis 4", "axis 5" },
            new[] { "z", "rz" },
            new[] { "u", "v" }
        };

        foreach (string[] pair in axisPairs)
        {
            AxisControl xAxis = FindDeviceAxis(device, pair[0]);
            AxisControl yAxis = FindDeviceAxis(device, pair[1]);

            if (xAxis == null || yAxis == null)
                continue;

            Vector2 candidate = new Vector2(xAxis.ReadValue(), yAxis.ReadValue());
            if (candidate.sqrMagnitude > 0.0001f)
                return candidate;
        }

        return Vector2.zero;
    }

    private static AxisControl FindDeviceAxis(InputDevice device, string requestedName)
    {
        string requested = requestedName.ToLowerInvariant().Replace("_", "").Replace(" ", "");

        foreach (InputControl control in device.allControls)
        {
            if (!(control is AxisControl axis))
                continue;

            string name = control.name.ToLowerInvariant().Replace("_", "").Replace(" ", "");
            string displayName = control.displayName.ToLowerInvariant().Replace("_", "").Replace(" ", "");
            string path = control.path.ToLowerInvariant().Replace("_", "").Replace(" ", "");

            bool rightStickX =
                requested == "rightstickx" &&
                (path.Contains("/rightstick/x") ||
                 path.Contains("/rightthumbstick/x") ||
                 path.Contains("/stick2/x"));

            bool rightStickY =
                requested == "rightsticky" &&
                (path.Contains("/rightstick/y") ||
                 path.Contains("/rightthumbstick/y") ||
                 path.Contains("/stick2/y"));

            if (name == requested ||
                displayName == requested ||
                path.EndsWith("/" + requested) ||
                rightStickX ||
                rightStickY)
            {
                return axis;
            }
        }

        return null;
    }

    private static AxisControl FindJoystickAxis(Joystick joystick, string requestedName)
    {
        string requested = requestedName.ToLowerInvariant().Replace("_", "");

        foreach (InputControl control in joystick.allControls)
        {
            if (!(control is AxisControl axis))
                continue;

            string name = control.name.ToLowerInvariant().Replace("_", "");
            string displayName = control.displayName.ToLowerInvariant().Replace("_", "");
            string path = control.path.ToLowerInvariant().Replace("_", "");

            if (name == requested ||
                displayName == requested ||
                path.EndsWith("/" + requested))
            {
                return axis;
            }
        }

        return null;
    }

    private static string GetDeviceAxisDebugString(InputDevice device)
    {
        if (device == null)
            return "no device";

        string result = string.Empty;

        foreach (InputControl control in device.allControls)
        {
            if (control is AxisControl axis)
                result += $"{control.name}={axis.ReadValue():0.00} ({control.path}), ";
        }

        return string.IsNullOrEmpty(result) ? "no axis controls" : result;
    }

    private static Vector2 ApplyStickDeadzone(Vector2 value, float deadzone)
    {
        float magnitude = value.magnitude;
        if (magnitude <= deadzone)
            return Vector2.zero;

        float remappedMagnitude = Mathf.InverseLerp(deadzone, 1f, magnitude);
        return value.normalized * remappedMagnitude;
    }

    private static bool WasPressed(Keyboard keyboard, KeyCode keyCode)
    {
        if (keyboard == null)
            return false;

        switch (keyCode)
        {
            case KeyCode.E: return keyboard.eKey.wasPressedThisFrame;
            case KeyCode.F: return keyboard.fKey.wasPressedThisFrame;
            default: return false;
        }
    }
#endif

    private void HandleOwnerInput()
    {
        PlayerInputFrame input = ReadInputFrame();

        HandleMovement(input.move, input.sprint);
        HandleLook(input.mouseLook, input.gamepadLook);

        if (input.dance1Pressed)
            SelectDance(1);
        else if (input.dance2Pressed)
            SelectDance(2);
        else if (input.dance3Pressed)
            SelectDance(3);

        if (input.interactPressed)
            TryInteract();

        if (input.pushPressed)
            RequestPush();
    }

    private void HandleMovement(Vector2 movementInput, bool sprint)
    {
        if (movementController == null)
            return;

        movementInput = Vector2.ClampMagnitude(movementInput, 1f);

        bool hasMovementInput = movementInput.sqrMagnitude > 0.01f;
        if (hasMovementInput)
            StopDancing();

        bool movingBackward = hasMovementInput && movementInput.y < -0.15f;
        localMovingBackward = movingBackward;

        if (IsOwner && replicatedBackwardMovement.Value != movingBackward)
            replicatedBackwardMovement.Value = movingBackward;

        if (hasMovementInput)
        {
            float movementAngle = Mathf.Atan2(movementInput.x, movementInput.y) * Mathf.Rad2Deg;

            // Forward/diagonal-forward: face the direction of travel.
            // Backward/diagonal-backward: face opposite travel so the reversed
            // walk clip moves the character backward while keeping its chest forward.
            if (movingBackward)
                movementAngle = Mathf.DeltaAngle(0f, movementAngle - 180f);

            localVisualFacingTarget = movementAngle;
        }
        else
        {
            localVisualFacingTarget = 0f;
        }

        Vector3 inputDirection =
            transform.right * movementInput.x +
            transform.forward * movementInput.y;

        float currentSpeed = sprint ? SprintSpeed : MoveSpeed;
        localPlanarSpeed = inputDirection.magnitude * currentSpeed;

        Vector3 movement = inputDirection * currentSpeed;

        if (movementController.isGrounded && verticalVelocity < 0f)
            verticalVelocity = -2f;
        else
            verticalVelocity -= Gravity * Time.deltaTime;

        movement.y = verticalVelocity;
        movement += pushVelocity;

        movementController.Move(movement * Time.deltaTime);

        pushVelocity = Vector3.MoveTowards(
            pushVelocity,
            Vector3.zero,
            PushDeceleration * Time.deltaTime
        );
    }

    private void HandleLook(Vector2 mouseDelta, Vector2 gamepadLook)
    {
        rightStickLookRate = Mathf.Clamp(rightStickLookRate, 30f, 300f);

        // Mouse input is a per-frame delta; controller input is an angular rate.
        // Both update the same target angles so they share one smooth response.
        targetYaw += mouseDelta.x * LookSensitivity;
        targetPitch -= mouseDelta.y * LookSensitivity;

        targetYaw += gamepadLook.x * rightStickLookRate * Time.deltaTime;
        targetPitch -= gamepadLook.y * rightStickLookRate * Time.deltaTime;

        targetYaw = ClampAngle(targetYaw, MinYaw, MaxYaw);
        targetPitch = ClampAngle(targetPitch, MinPitch, MaxPitch);

        float smoothing = Mathf.Max(0.01f, lookSmoothTime);
        yaw = Mathf.SmoothDampAngle(
            yaw,
            targetYaw,
            ref yawSmoothVelocity,
            smoothing
        );
        pitch = Mathf.SmoothDampAngle(
            pitch,
            targetPitch,
            ref pitchSmoothVelocity,
            smoothing
        );

        transform.rotation = Quaternion.Euler(0f, yaw, 0f);

        if (playerCamera != null)
            playerCamera.transform.localRotation = Quaternion.Euler(pitch, 0f, 0f);
    }

    public void SetMouseSensitivity(float value)
    {
        if (!IsOwner)
            return;

        LookSensitivity = Mathf.Clamp(value, 0.01f, 10f);
    }

    public void SetPlayerName(string value)
    {
        if (!IsOwner)
            return;

        string safeName = string.IsNullOrWhiteSpace(value)
            ? $"Player {OwnerClientId + 1}"
            : value.Trim();

        // FixedString64Bytes can store up to 64 UTF-8 bytes.
        // Limiting to 16 UTF-16 code units safely fits common characters and emoji.
        if (safeName.Length > 16)
            safeName = safeName.Substring(0, 16);

        networkPlayerName.Value = new FixedString64Bytes(safeName);
        PlayerPresentationChanged?.Invoke(this);
    }

    public void SetVivoxPlayerId(string playerId)
    {
        if (!IsOwner || string.IsNullOrWhiteSpace(playerId))
            return;

        networkVivoxPlayerId.Value = new FixedString64Bytes(playerId);
        PlayerPresentationChanged?.Invoke(this);
    }

    // Temporary random colors can later be replaced by the color chosen in the lobby.
    public void SetPlayerColor(Color32 color)
    {
        uint packedColor = PackPlayerColor(color);

        if (IsServer)
            replicatedPlayerColor.Value = packedColor;
        else if (IsOwner)
            SetPlayerColorServerRpc(packedColor);
    }

    [ServerRpc]
    /// <summary>Called only by the Host after validating a money pickup.</summary>
    public bool AddMoneyFromServer(int amount)
    {
        if (!IsServer || !IsSpawned || amount <= 0)
            return false;

        long total = (long)moneyBalance.Value + amount;
        moneyBalance.Value = (int)Math.Min(int.MaxValue, total);
        return true;
    }

    /// <summary>Replicates the existing PickUp Animator trigger to every player.</summary>
    public void PlayMoneyPickupAnimationFromServer()
    {
        if (!IsServer || !IsSpawned || Time.time < nextMoneyPickupAnimationTime)
            return;

        nextMoneyPickupAnimationTime = Time.time + 0.22f;

        if (!hasPickupTriggerParameter)
        {
            if (!warnedMissingPickupTrigger)
            {
                warnedMissingPickupTrigger = true;
                Debug.LogWarning("[PlayerNetwork] Money was collected, but the Animator has no Trigger parameter named '" + pickupTriggerParameter + "'.", this);
            }
            return;
        }

        PlayActionAnimationClientRpc((byte)NetworkInteractableAnimation.PickUp);
    }

    private void SetPlayerColorServerRpc(uint packedColor, ServerRpcParams rpcParams = default)
    {
        if (rpcParams.Receive.SenderClientId != OwnerClientId)
            return;

        replicatedPlayerColor.Value = packedColor;
    }

    public void SelectDance(int danceIndex)
    {
        if (!IsOwner || danceIndex < 1 || danceIndex > 3)
            return;

        danceSelection.Value = danceIndex;
        ApplyDanceSelection(danceIndex);
    }

    public void StopDancing()
    {
        if (!IsOwner || danceSelection.Value == 0)
            return;

        danceSelection.Value = 0;
        ApplyDanceSelection(0);
    }

    /// <summary>
    /// Call this on the Host/Server when the player enters or leaves the lobby.
    /// The value is replicated so every client applies the same sitting state.
    /// </summary>
    public void SetInLobby(bool value)
    {
        if (!IsServer)
        {
            Debug.LogWarning("[PlayerNetwork] SetInLobby must be called by the Host/Server.", this);
            return;
        }

        lobbyState.Value = value;
    }

    private void OnLobbyStateChanged(bool previousValue, bool newValue)
    {
        ApplyLobbyState(newValue);
    }

    private void ApplyLobbyState(bool value)
    {
        if (playerAnimator != null && hasLobbyParameter)
            SetAnimatorBool(lobbyHash, value);

        ApplyDanceActiveState();
    }

    private void OnDanceSelectionChanged(int previousValue, int newValue)
    {
        ApplyDanceSelection(newValue);
    }

    private void ApplyDanceSelection(int danceIndex)
    {
        if (playerAnimator == null)
            return;

        if (hasDanceParameter)
            SetAnimatorInteger(danceIndexHash, danceIndex);

        ApplyDanceActiveState();
    }

    private void ApplyDanceActiveState()
    {
        if (playerAnimator != null && hasDanceActiveParameter)
        {
            bool danceIsSelected = danceSelection.Value > 0 && !lobbyState.Value;
            SetAnimatorBool(danceActiveHash, danceIsSelected);
        }
    }

    private void OnPlayerNameChanged(
        FixedString64Bytes previousValue,
        FixedString64Bytes newValue)
    {
        ApplyPlayerName(newValue.ToString());
        PlayerPresentationChanged?.Invoke(this);
    }

    private void ApplyPlayerName(string value)
    {
        if (playerNameTag != null && !string.IsNullOrWhiteSpace(value))
            playerNameTag.SetPlayerName(value);
    }

    private void UpdateVisualFacing()
    {
        if (modelFacingPivot == null)
            return;

        if (IsOwner)
        {
            localVisualFacingAngle = Mathf.SmoothDampAngle(
                localVisualFacingAngle,
                localVisualFacingTarget,
                ref localVisualFacingVelocity,
                visualFacingSmoothTime
            );

            if (Mathf.Abs(Mathf.DeltaAngle(
                    replicatedVisualFacingAngle.Value,
                    localVisualFacingAngle
                )) > 0.5f)
            {
                replicatedVisualFacingAngle.Value = localVisualFacingAngle;
            }

            modelFacingPivot.localRotation =
                modelFacingBaseRotation * Quaternion.Euler(0f, localVisualFacingAngle, 0f);
        }
        else
        {
            remoteVisualFacingAngle = Mathf.SmoothDampAngle(
                remoteVisualFacingAngle,
                replicatedVisualFacingAngle.Value,
                ref remoteVisualFacingVelocity,
                visualFacingSmoothTime
            );

            modelFacingPivot.localRotation =
                modelFacingBaseRotation * Quaternion.Euler(0f, remoteVisualFacingAngle, 0f);
        }
    }

    private void PublishHeadLookPitch()
    {
        if (!IsOwner || !IsSpawned || Time.unscaledTime < nextHeadLookSyncTime)
            return;

        if (Mathf.Abs(replicatedHeadLookPitch.Value - pitch) >= 0.35f)
            replicatedHeadLookPitch.Value = pitch;

        nextHeadLookSyncTime = Time.unscaledTime + headLookSyncInterval;
    }

    private void UpdateHeadTilt()
    {
        Transform tiltPivot = neckBone != null ? neckBone : headBone;
        if (tiltPivot == null || maxNeckTiltAngle <= 0f || neckTiltMultiplier <= 0f)
            return;

        float sourcePitch = IsOwner ? pitch : replicatedHeadLookPitch.Value;
        float targetTilt = Mathf.Clamp(
            sourcePitch * neckTiltMultiplier,
            -maxNeckTiltAngle,
            maxNeckTiltAngle
        );

        headTiltAngle = Mathf.SmoothDampAngle(
            headTiltAngle,
            targetTilt,
            ref headTiltVelocity,
            headTiltSmoothTime
        );

        // Rotate around the model's right axis in world space. Humanoid rigs can
        // use different local neck-bone axes, so local X may create a sideways tilt.
        // Animator has already evaluated this frame, so this remains additive
        // without accumulating from the previous frame.
        Vector3 pitchAxis = playerAnimator != null
            ? playerAnimator.transform.right
            : transform.right;
        tiltPivot.rotation = Quaternion.AngleAxis(headTiltAngle, pitchAxis) * tiltPivot.rotation;
    }

    private void InitializeReverseWalkPlayable()
    {
        if (playerAnimator == null || playerAnimator.runtimeAnimatorController == null)
            return;

        if (backwardWalkClip == null)
        {
            AnimationClip[] clips = playerAnimator.runtimeAnimatorController.animationClips;
            foreach (AnimationClip clip in clips)
            {
                if (clip == null)
                    continue;

                string clipName = clip.name.ToLowerInvariant();
                if (clipName.Contains("walk") &&
                    !clipName.Contains("back") &&
                    !clipName.Contains("run"))
                {
                    backwardWalkClip = clip;
                    break;
                }
            }
        }

        if (backwardWalkClip == null)
        {
            Debug.LogWarning(
                "[PlayerNetwork] No walk clip was found automatically. " +
                "Assign the forward walk clip to Backward Walk Clip to enable reverse backpedaling.",
                this
            );
            return;
        }

        try
        {
            RuntimeAnimatorController controller = playerAnimator.runtimeAnimatorController;

            animationGraph = PlayableGraph.Create($"PlayerAnimation_{OwnerClientId}");
            animationGraph.SetTimeUpdateMode(DirectorUpdateMode.GameTime);

            animatorControllerPlayable =
                AnimatorControllerPlayable.Create(animationGraph, controller);

            animationLayerMixer = AnimationLayerMixerPlayable.Create(animationGraph, 2);
            animationGraph.Connect(animatorControllerPlayable, 0, animationLayerMixer, 0);
            animationLayerMixer.SetInputWeight(0, 1f);
            animationLayerMixer.SetInputWeight(1, 0f);
            animationLayerMixer.SetLayerAdditive(1, false);

            reverseWalkPlayable = AnimationClipPlayable.Create(animationGraph, backwardWalkClip);
            reverseWalkPlayable.SetApplyFootIK(true);
            reverseWalkPlayable.SetApplyPlayableIK(true);
            reverseWalkPlayable.SetSpeed(0d);
            animationGraph.Connect(reverseWalkPlayable, 0, animationLayerMixer, 1);

            AnimationPlayableOutput output = AnimationPlayableOutput.Create(
                animationGraph,
                "PlayerAnimationOutput",
                playerAnimator
            );
            output.SetSourcePlayable(animationLayerMixer);

            animationGraph.Play();
            reverseWalkTime = Mathf.Max(0f, backwardWalkClip.length - 0.0001f);
            reverseWalkPlayable.SetTime(reverseWalkTime);
            hasReverseWalkPlayable = true;
        }
        catch (Exception exception)
        {
            hasReverseWalkPlayable = false;
            if (animationGraph.IsValid())
                animationGraph.Destroy();

            Debug.LogError(
                $"[PlayerNetwork] Could not initialize reverse-walk playback: {exception.Message}",
                this
            );
        }
    }

    private void UpdateReverseWalkAnimation()
    {
        if (!hasReverseWalkPlayable || !animationGraph.IsValid())
            return;

        bool shouldPlayBackward = IsOwner
            ? localMovingBackward
            : replicatedBackwardMovement.Value;

        float targetWeight = shouldPlayBackward ? 1f : 0f;
        reverseWalkLayerWeight = Mathf.MoveTowards(
            reverseWalkLayerWeight,
            targetWeight,
            reverseWalkBlendSpeed * Time.deltaTime
        );

        animationLayerMixer.SetInputWeight(1, reverseWalkLayerWeight);

        if (shouldPlayBackward)
        {
            if (!wasMovingBackward)
                reverseWalkTime = Mathf.Max(0f, backwardWalkClip.length - 0.0001f);
            else
                reverseWalkTime -= Time.deltaTime;

            reverseWalkTime = Mathf.Repeat(
                reverseWalkTime,
                Mathf.Max(0.01f, backwardWalkClip.length)
            );

            reverseWalkPlayable.SetTime(reverseWalkTime);
        }

        wasMovingBackward = shouldPlayBackward;
    }

    private void SetAnimatorBool(int hash, bool value)
    {
        if (animatorControllerPlayable.IsValid())
            animatorControllerPlayable.SetBool(hash, value);
        else if (playerAnimator != null)
            playerAnimator.SetBool(hash, value);
    }

    private void SetAnimatorInteger(int hash, int value)
    {
        if (animatorControllerPlayable.IsValid())
            animatorControllerPlayable.SetInteger(hash, value);
        else if (playerAnimator != null)
            playerAnimator.SetInteger(hash, value);
    }

    private void SetAnimatorFloat(int hash, float value)
    {
        if (animatorControllerPlayable.IsValid())
            animatorControllerPlayable.SetFloat(hash, value);
        else if (playerAnimator != null)
            playerAnimator.SetFloat(hash, value);
    }

    private void SetAnimatorTrigger(int hash)
    {
        if (animatorControllerPlayable.IsValid())
            animatorControllerPlayable.SetTrigger(hash);
        else if (playerAnimator != null)
            playerAnimator.SetTrigger(hash);
    }

    private void ResetAnimatorTrigger(int hash)
    {
        if (animatorControllerPlayable.IsValid())
            animatorControllerPlayable.ResetTrigger(hash);
        else if (playerAnimator != null)
            playerAnimator.ResetTrigger(hash);
    }

    private void UpdateMovementAnimation()
    {
        if (playerAnimator == null || !hasMovementSpeedParameter)
            return;

        if (IsOwner)
        {
            // The local player's value is based on actual movement input,
            // not transform displacement, so it remains stable at any tick rate.
            float walkSpeed = Mathf.Max(0.1f, MoveSpeed);
            float runSpeed = Mathf.Max(walkSpeed + 0.1f, SprintSpeed);

            float normalizedSpeed = localPlanarSpeed <= walkSpeed
                ? 0.5f * Mathf.Clamp01(localPlanarSpeed / walkSpeed)
                : 0.5f + 0.5f * Mathf.Clamp01(
                    (localPlanarSpeed - walkSpeed) / (runSpeed - walkSpeed)
                );

            normalizedSpeed = Mathf.Clamp01(normalizedSpeed);

            // Avoid network traffic for insignificant floating-point noise,
            // but always publish an idle transition.
            if (Mathf.Abs(replicatedMovementParameter.Value - normalizedSpeed) >= 0.015f ||
                (normalizedSpeed <= 0.001f && replicatedMovementParameter.Value > 0.001f))
            {
                replicatedMovementParameter.Value = normalizedSpeed;
            }

            SetAnimatorFloat(movementSpeedHash, normalizedSpeed);
        }
        else
        {
            // The replicated value changes at network tick rate. Smooth it at
            // render rate so remote Blend Trees do not snap/interruption-cycle.
            remoteMovementParameter = Mathf.SmoothDamp(
                remoteMovementParameter,
                replicatedMovementParameter.Value,
                ref remoteMovementParameterVelocity,
                Mathf.Max(0.01f, remoteAnimationSmoothTime)
            );

            SetAnimatorFloat(movementSpeedHash, remoteMovementParameter);
        }
    }

    private void CacheAnimatorParameters()
    {
        // Accept common controller naming variants as well as the Inspector override.
        hasDanceParameter =
            TryGetAnimatorParameter(
                danceIndexParameter,
                AnimatorControllerParameterType.Int,
                out danceIndexHash
            ) ||
            TryGetAnimatorParameter(
                "DanceIndex",
                AnimatorControllerParameterType.Int,
                out danceIndexHash
            ) ||
            TryGetAnimatorParameter(
                "Index",
                AnimatorControllerParameterType.Int,
                out danceIndexHash
            );

        // Supports both the older "Speed" parameter and the newer "MoveSpeed" setup.
        hasMovementSpeedParameter =
            TryGetAnimatorParameter(
                movementSpeedParameter,
                AnimatorControllerParameterType.Float,
                out movementSpeedHash
            ) ||
            TryGetAnimatorParameter(
                "MoveSpeed",
                AnimatorControllerParameterType.Float,
                out movementSpeedHash
            ) ||
            TryGetAnimatorParameter(
                "Speed",
                AnimatorControllerParameterType.Float,
                out movementSpeedHash
            );

        hasDanceActiveParameter = TryGetAnimatorParameter(
            danceActiveParameter,
            AnimatorControllerParameterType.Bool,
            out danceActiveHash
        );

        hasLobbyParameter = TryGetAnimatorParameter(
            lobbyParameter,
            AnimatorControllerParameterType.Bool,
            out lobbyHash
        );

        hasPunchTriggerParameter = TryGetAnimatorParameter(
            punchTriggerParameter,
            AnimatorControllerParameterType.Trigger,
            out punchTriggerHash
        );

        hasPickupTriggerParameter = TryGetAnimatorParameter(
            pickupTriggerParameter,
            AnimatorControllerParameterType.Trigger,
            out pickupTriggerHash
        );

        hasInteractTriggerParameter = TryGetAnimatorParameter(
            interactTriggerParameter,
            AnimatorControllerParameterType.Trigger,
            out interactTriggerHash
        );

        if (!hasMovementSpeedParameter)
            Debug.LogWarning("[PlayerNetwork] Animator has no float parameter named MoveSpeed or Speed. Movement Blend Tree will not update.", this);

        if (!hasDanceParameter)
            Debug.LogWarning($"[PlayerNetwork] Animator has no int parameter named '{danceIndexParameter}'.", this);

        if (!hasDanceActiveParameter)
            Debug.LogWarning($"[PlayerNetwork] Animator has no bool parameter named '{danceActiveParameter}'.", this);
    }

    private bool TryGetAnimatorParameter(
        string parameterName,
        AnimatorControllerParameterType parameterType,
        out int parameterHash)
    {
        parameterHash = 0;

        if (playerAnimator == null || string.IsNullOrWhiteSpace(parameterName))
            return false;

        int candidateHash = Animator.StringToHash(parameterName);

        if (!HasAnimatorParameter(candidateHash, parameterType))
            return false;

        parameterHash = candidateHash;
        return true;
    }

    private void CacheHeadBone()
    {
        headBone = null;
        neckBone = null;

        if (playerAnimator == null)
            return;

        if (playerAnimator.avatar != null &&
            playerAnimator.avatar.isValid &&
            playerAnimator.avatar.isHuman)
        {
            neckBone = playerAnimator.GetBoneTransform(HumanBodyBones.Neck);
            headBone = playerAnimator.GetBoneTransform(HumanBodyBones.Head);
        }

        if (neckBone == null)
            neckBone = FindChildByName(playerAnimator.transform, "Neck");

        if (headBone == null)
            headBone = FindChildByName(playerAnimator.transform, "Head");

        if (neckBone == null)
        {
            Debug.LogWarning(
                "[PlayerNetwork] No Neck bone found. Head tilt will fall back to the Head bone.",
                this
            );
        }
    }

    private Transform FindChildByName(Transform parent, string targetName)
    {
        for (int i = 0; i < parent.childCount; i++)
        {
            Transform child = parent.GetChild(i);

            if (string.Equals(child.name, targetName, StringComparison.OrdinalIgnoreCase))
                return child;

            Transform result = FindChildByName(child, targetName);
            if (result != null)
                return result;
        }

        return null;
    }

    private void SetupCameraRig()
    {
        if (playerCamera == null)
            return;

        // Preserve the eye position configured on the prefab, then detach the
        // camera from the animated head bone so idle/turn animations cannot rotate it.
        Vector3 initialCameraWorldPosition = playerCamera.transform.position;

        cameraPivot = new GameObject("PlayerCameraPivot").transform;
        cameraPivot.SetParent(transform, false);
        cameraPivot.localPosition = transform.InverseTransformPoint(initialCameraWorldPosition);
        cameraPivot.localRotation = Quaternion.identity;
        baseCameraPivotLocalPosition = cameraPivot.localPosition;

        if (headBone != null)
        {
            cameraHeadOffsetLocal = transform.InverseTransformVector(
                initialCameraWorldPosition - headBone.position
            );
        }

        playerCamera.transform.SetParent(cameraPivot, false);
        playerCamera.transform.localPosition = Vector3.zero;
        playerCamera.transform.localRotation = Quaternion.Euler(pitch, 0f, 0f);
        playerCamera.transform.localScale = Vector3.one;
    }

    private void LateUpdate()
    {
        // The camera follows head position only. Its rotation remains controlled
        // by the player look input and is deliberately independent of head animation.
        if (IsOwner && cameraPivot != null && headBone != null)
        {
            Vector3 desiredLocalPosition =
                transform.InverseTransformPoint(headBone.position) + cameraHeadOffsetLocal;

            Vector3 headOffset = desiredLocalPosition - baseCameraPivotLocalPosition;
            if (headOffset.sqrMagnitude > maxHeadCameraOffset * maxHeadCameraOffset)
                headOffset = headOffset.normalized * maxHeadCameraOffset;

            desiredLocalPosition = baseCameraPivotLocalPosition + headOffset;

            cameraPivot.localPosition = Vector3.SmoothDamp(
                cameraPivot.localPosition,
                desiredLocalPosition,
                ref cameraPivotVelocity,
                Mathf.Max(0.01f, cameraFollowSmoothTime)
            );
        }

        // Add the subtle head tilt after animation evaluation on every client.
        UpdateHeadTilt();
    }

    private bool HasAnimatorParameter(
        int parameterHash,
        AnimatorControllerParameterType parameterType)
    {
        foreach (AnimatorControllerParameter parameter in playerAnimator.parameters)
        {
            if (parameter.nameHash == parameterHash && parameter.type == parameterType)
                return true;
        }

        return false;
    }

    private void TryInteract()
    {
        if (playerCamera == null)
            return;

        Ray ray = new Ray(
            playerCamera.transform.position,
            playerCamera.transform.forward
        );

        if (!Physics.Raycast(
                ray,
                out RaycastHit hit,
                InteractionDistance,
                interactableLayers,
                QueryTriggerInteraction.Collide))
        {
            return;
        }

        NetworkInteractable interactable =
            hit.collider.GetComponentInParent<NetworkInteractable>();

        if (interactable == null || !interactable.IsSpawned)
            return;

        RequestInteractServerRpc(
            new NetworkObjectReference(interactable.NetworkObject)
        );
    }

    [ServerRpc(RequireOwnership = true)]
    private void RequestInteractServerRpc(
        NetworkObjectReference targetReference,
        ServerRpcParams rpcParams = default)
    {
        if (rpcParams.Receive.SenderClientId != OwnerClientId)
            return;

        if (!targetReference.TryGet(out NetworkObject targetObject))
            return;

        if (targetObject == null || !targetObject.IsSpawned)
            return;

        NetworkInteractable interactable =
            targetObject.GetComponent<NetworkInteractable>();

        if (interactable == null)
            return;

        Vector3 eyePosition = transform.position + Vector3.up;
        Vector3 targetOffset = targetObject.transform.position - eyePosition;

        float targetDistance = targetOffset.magnitude;
        if (targetDistance > InteractionDistance)
            return;

        // If another collider blocks the line between the player and target,
        // reject the request. The client raycast is repeated here on the host.
        if (targetDistance > 0.001f &&
            Physics.Raycast(
                eyePosition,
                targetOffset.normalized,
                out RaycastHit serverHit,
                targetDistance + 0.15f,
                interactableLayers,
                QueryTriggerInteraction.Collide))
        {
            NetworkInteractable visibleInteractable =
                serverHit.collider.GetComponentInParent<NetworkInteractable>();

            if (visibleInteractable != interactable)
                return;
        }

        Vector3 flatDirection = targetObject.transform.position - transform.position;
        flatDirection.y = 0f;

        if (flatDirection.sqrMagnitude > 0.01f &&
            Vector3.Dot(transform.forward, flatDirection.normalized) < 0.1f)
        {
            return;
        }

        if (!interactable.CanInteract(this))
            return;

        interactable.InteractServer(this);

        byte interactionAction = (byte)interactable.AnimationOnInteract;
        if (interactionAction != (byte)NetworkInteractableAnimation.None)
            PlayActionAnimationClientRpc(interactionAction);
    }

    [ClientRpc]
    private void PlayActionAnimationClientRpc(byte action)
    {
        if (playerAnimator == null)
            return;

        int triggerHash = 0;

        if (action == (byte)NetworkInteractableAnimation.Interact &&
            hasInteractTriggerParameter)
        {
            triggerHash = interactTriggerHash;
        }
        else if (action == (byte)NetworkInteractableAnimation.PickUp &&
                 hasPickupTriggerParameter)
        {
            triggerHash = pickupTriggerHash;
        }
        else if (action == PunchAnimationAction && hasPunchTriggerParameter)
        {
            triggerHash = punchTriggerHash;
        }

        if (triggerHash == 0)
            return;

        // Clear other action triggers so a previous request cannot fire later.
        if (hasPunchTriggerParameter)
            ResetAnimatorTrigger(punchTriggerHash);

        if (hasPickupTriggerParameter)
            ResetAnimatorTrigger(pickupTriggerHash);

        if (hasInteractTriggerParameter)
            ResetAnimatorTrigger(interactTriggerHash);

        SetAnimatorTrigger(triggerHash);
    }

    private void RequestPush()
    {
        if (Time.time < nextLocalPushRequestTime)
            return;

        nextLocalPushRequestTime = Time.time + PushCooldown;
        RequestPushServerRpc();
    }

    [ServerRpc(RequireOwnership = true)]
    private void RequestPushServerRpc(ServerRpcParams rpcParams = default)
    {
        if (rpcParams.Receive.SenderClientId != OwnerClientId)
            return;

        if (Time.time < nextServerPushTime)
            return;

        PlayerNetwork target = FindPushTarget();

        if (target == null)
            return;

        nextServerPushTime = Time.time + PushCooldown;

        PlayActionAnimationClientRpc(PunchAnimationAction);

        Vector3 pushDirection = target.transform.position - transform.position;
        pushDirection.y = 0f;

        if (pushDirection.sqrMagnitude < 0.001f)
            return;

        pushDirection.Normalize();

        Vector3 impulse = pushDirection * PushStrength;

        ClientRpcParams targetClient = new ClientRpcParams
        {
            Send = new ClientRpcSendParams
            {
                TargetClientIds = new[] { target.OwnerClientId }
            }
        };

        target.ReceivePushClientRpc(impulse, targetClient);
    }

    private PlayerNetwork FindPushTarget()
    {
        PlayerNetwork bestTarget = null;
        float bestDistance = PushRange;

        // This searches all spawned players, so it also supports a future four-player match.
        PlayerNetwork[] players = FindObjectsOfType<PlayerNetwork>();

        foreach (PlayerNetwork candidate in players)
        {
            if (candidate == this || !candidate.IsSpawned)
                continue;

            Vector3 offset = candidate.transform.position - transform.position;
            offset.y = 0f;

            float distance = offset.magnitude;

            if (distance <= 0.001f || distance > bestDistance)
                continue;

            float facing = Vector3.Dot(transform.forward, offset / distance);

            if (facing < PushFacingThreshold)
                continue;

            bestDistance = distance;
            bestTarget = candidate;
        }

        return bestTarget;
    }

    [ClientRpc]
    private void ReceivePushClientRpc(
        Vector3 impulse,
        ClientRpcParams clientRpcParams = default)
    {
        // Only the pushed player's owning client moves its CharacterController.
        if (!IsOwner)
            return;

        pushVelocity += impulse;
    }

    protected float ClampAngle(float angle, float min, float max)
    {
        if (angle < -360f)
            angle += 360f;

        if (angle > 360f)
            angle -= 360f;

        return Mathf.Clamp(angle, min, max);
    }

    protected void ToggleControl()
    {
        if (playerCamera != null)
            playerCamera.enabled = isControlling;

        if (playerAudioListener != null)
            playerAudioListener.enabled = isControlling;

        if (!IsOwner)
            return;

        Cursor.lockState = isControlling
            ? CursorLockMode.Locked
            : CursorLockMode.None;

        Cursor.visible = !isControlling;
    }

    // Used by the held scoreboard overlay. This pauses player input and changes
    // cursor state without disabling the camera or audio listener.
    public void SetGameplayInputEnabled(bool enabled)
    {
        if (!IsOwner)
            return;

        isControlling = enabled;
        Cursor.lockState = enabled
            ? CursorLockMode.Locked
            : CursorLockMode.None;
        Cursor.visible = !enabled;
    }

    private void RefreshReplicatedPing()
    {
        nextPingRefreshTime = Time.unscaledTime + PingRefreshInterval;

        NetworkManager manager = NetworkManager.Singleton;
        if (manager == null || manager.NetworkConfig == null ||
            manager.NetworkConfig.NetworkTransport == null)
            return;

        ulong rtt = manager.NetworkConfig.NetworkTransport.GetCurrentRtt(OwnerClientId);
        ushort value = (ushort)Math.Min(rtt, (ulong)(ushort.MaxValue - 1));

        if (replicatedPingMilliseconds.Value != value)
            replicatedPingMilliseconds.Value = value;
    }

    private void OnMoneyBalanceChanged(int previousValue, int newValue)
    {
        MoneyBalanceChanged?.Invoke(previousValue, newValue);
        PlayerPresentationChanged?.Invoke(this);
    }

    private void OnPlayerColorChanged(uint previousValue, uint newValue)
    {
        PlayerPresentationChanged?.Invoke(this);
    }

    private void OnPingChanged(ushort previousValue, ushort newValue)
    {
        PlayerPresentationChanged?.Invoke(this);
    }

    private void OnMatchVoiceChannelChanged(
        FixedString128Bytes previousValue,
        FixedString128Bytes newValue)
    {
        if (networkSpawnInitialized && IsOwner &&
            !string.IsNullOrEmpty(newValue.ToString()))
            LocalMatchVoiceChannelReady?.Invoke(this);
    }

    private void OnVivoxPlayerIdChanged(
        FixedString64Bytes previousValue,
        FixedString64Bytes newValue)
    {
        PlayerPresentationChanged?.Invoke(this);
    }

    private static Color32 CreateRandomPlayerColor()
    {
        Color color = Color.HSVToRGB(
            UnityEngine.Random.value,
            0.72f,
            0.95f
        );

        return new Color32(
            (byte)Mathf.RoundToInt(color.r * 255f),
            (byte)Mathf.RoundToInt(color.g * 255f),
            (byte)Mathf.RoundToInt(color.b * 255f),
            255
        );
    }

    private static uint PackPlayerColor(Color32 color)
    {
        return ((uint)color.r << 24) |
               ((uint)color.g << 16) |
               ((uint)color.b << 8) |
               color.a;
    }

    private static Color32 UnpackPlayerColor(uint packedColor)
    {
        if (packedColor == 0u)
            return Color.white;

        return new Color32(
            (byte)(packedColor >> 24),
            (byte)(packedColor >> 16),
            (byte)(packedColor >> 8),
            (byte)packedColor
        );
    }

    public override void OnNetworkDespawn()
    {
        danceSelection.OnValueChanged -= OnDanceSelectionChanged;
        moneyBalance.OnValueChanged -= OnMoneyBalanceChanged;

        if (animationGraph.IsValid())
            animationGraph.Destroy();
        hasReverseWalkPlayable = false;
        networkPlayerName.OnValueChanged -= OnPlayerNameChanged;
        lobbyState.OnValueChanged -= OnLobbyStateChanged;
        replicatedPlayerColor.OnValueChanged -= OnPlayerColorChanged;
        replicatedPingMilliseconds.OnValueChanged -= OnPingChanged;
        matchVoiceChannelName.OnValueChanged -= OnMatchVoiceChannelChanged;
        networkVivoxPlayerId.OnValueChanged -= OnVivoxPlayerIdChanged;

        if (IsOwner)
        {
            if (LocalPlayerCamera == playerCamera)
                LocalPlayerCamera = null;

            LocalPlayerDespawned?.Invoke(this);
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }
    }
}