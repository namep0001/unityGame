using System;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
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
    [SerializeField, Min(1f)] private float GamepadLookSensitivity = 180f;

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

    private readonly NetworkVariable<FixedString64Bytes> networkPlayerName =
        new NetworkVariable<FixedString64Bytes>(
            default,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Owner
        );

    private CharacterController movementController;
    private Camera playerCamera;
    private AudioListener playerAudioListener;

    private bool isControlling;
    private bool hasDanceParameter;
    private bool hasMovementSpeedParameter;
    private bool hasDanceActiveParameter;
    private bool hasLobbyParameter;
    private bool hasPunchTriggerParameter;
    private bool hasPickupTriggerParameter;
    private bool hasInteractTriggerParameter;

    private Transform headBone;
    private Transform cameraPivot;
    private Vector3 baseCameraPivotLocalPosition;
    private Vector3 cameraHeadOffsetLocal;
    private Vector3 cameraPivotVelocity;
    private float localPlanarSpeed;
    private float remoteMovementParameter;
    private float remoteMovementParameterVelocity;

    [Header("Remote Animation")]
    [SerializeField, Min(0.01f)] private float remoteAnimationSmoothTime = 0.12f;

    private float yaw;
    private float pitch;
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
        isControlling = IsOwner;

        if (playerAnimator != null)
        {
            playerAnimator.enabled = true;
            playerAnimator.applyRootMotion = false;
            playerAnimator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            CacheAnimatorParameters();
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
            footGrounding.Initialize(playerAnimator);

        remoteMovementParameter = replicatedMovementParameter.Value;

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
        networkPlayerName.OnValueChanged += OnPlayerNameChanged;
        lobbyState.OnValueChanged += OnLobbyStateChanged;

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
    }

    private void Update()
    {
        if (IsOwner && isControlling)
            HandleOwnerInput();

        UpdateMovementAnimation();
    }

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
            input.mouseLook = mouse.delta.ReadValue();

        Gamepad gamepad = Gamepad.current;
        if (gamepad != null)
        {
            Vector2 leftStick = gamepad.leftStick.ReadValue();
            if (leftStick.sqrMagnitude > input.move.sqrMagnitude)
                input.move = leftStick;

            input.gamepadLook = gamepad.rightStick.ReadValue();
            input.sprint |= gamepad.leftShoulder.isPressed || gamepad.leftStickButton.isPressed;

            // Xbox: A/B/X/Y. PlayStation: Cross/Circle/Square/Triangle.
            input.interactPressed |= gamepad.buttonSouth.wasPressedThisFrame;
            input.pushPressed |= gamepad.buttonEast.wasPressedThisFrame;
            input.dance1Pressed |= gamepad.buttonWest.wasPressedThisFrame;
            input.dance2Pressed |= gamepad.buttonNorth.wasPressedThisFrame;
            input.dance3Pressed |= gamepad.rightShoulder.wasPressedThisFrame;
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
        return input;
    }

#if ENABLE_INPUT_SYSTEM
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
        yaw += mouseDelta.x * LookSensitivity;
        pitch -= mouseDelta.y * LookSensitivity;

        yaw += gamepadLook.x * GamepadLookSensitivity * Time.deltaTime;
        pitch -= gamepadLook.y * GamepadLookSensitivity * Time.deltaTime;

        yaw = ClampAngle(yaw, MinYaw, MaxYaw);
        pitch = ClampAngle(pitch, MinPitch, MaxPitch);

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
        if (IsOwner)
            danceSelection.Value = 0;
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
            playerAnimator.SetBool(lobbyHash, value);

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
            playerAnimator.SetInteger(danceIndexHash, danceIndex);

        ApplyDanceActiveState();
    }

    private void ApplyDanceActiveState()
    {
        if (playerAnimator != null && hasDanceActiveParameter)
        {
            bool danceIsSelected = danceSelection.Value > 0 && !lobbyState.Value;
            playerAnimator.SetBool(danceActiveHash, danceIsSelected);
        }
    }

    private void OnPlayerNameChanged(
        FixedString64Bytes previousValue,
        FixedString64Bytes newValue)
    {
        ApplyPlayerName(newValue.ToString());
    }

    private void ApplyPlayerName(string value)
    {
        if (playerNameTag != null && !string.IsNullOrWhiteSpace(value))
            playerNameTag.SetPlayerName(value);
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

            playerAnimator.SetFloat(movementSpeedHash, normalizedSpeed);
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

            playerAnimator.SetFloat(movementSpeedHash, remoteMovementParameter);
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

        if (playerAnimator == null)
            return;

        if (playerAnimator.avatar != null &&
            playerAnimator.avatar.isValid &&
            playerAnimator.avatar.isHuman)
        {
            headBone = playerAnimator.GetBoneTransform(HumanBodyBones.Head);
        }

        if (headBone == null)
            headBone = FindChildByName(playerAnimator.transform, "Head");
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
        // Follow only head position with a small clamped offset and damping.
        // Camera rotation remains independent from the animated head rotation.
        if (!IsOwner || cameraPivot == null || headBone == null)
            return;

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
            playerAnimator.ResetTrigger(punchTriggerHash);

        if (hasPickupTriggerParameter)
            playerAnimator.ResetTrigger(pickupTriggerHash);

        if (hasInteractTriggerParameter)
            playerAnimator.ResetTrigger(interactTriggerHash);

        playerAnimator.SetTrigger(triggerHash);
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

    public override void OnNetworkDespawn()
    {
        danceSelection.OnValueChanged -= OnDanceSelectionChanged;
        networkPlayerName.OnValueChanged -= OnPlayerNameChanged;
        lobbyState.OnValueChanged -= OnLobbyStateChanged;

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
