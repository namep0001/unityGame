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
    [Tooltip("Follow animated head position gently, without inheriting head rotation.")]
    [SerializeField] private bool followHeadPosition = true;
    [SerializeField, Min(0f)] private float cameraFollowSmoothTime = 0.16f;
    [Tooltip("Maximum camera movement caused by head animation, in metres.")]
    [SerializeField, Range(0f, 0.25f)] private float maxHeadCameraOffset = 0.10f;

    [Header("Controller")]
    [SerializeField, Range(0.05f, 0.5f)] private float controllerLookDeadzone = 0.15f;
    [SerializeField] private float controllerLookSensitivity = 140f;
    [SerializeField] private float controllerMoveDeadzone = 0.15f;

    [Header("Head Look")]
    [SerializeField] private bool animateHeadLook = true;
    [SerializeField, Range(0f, 1f)] private float headLookWeight = 0.55f;
    [SerializeField, Range(0f, 70f)] private float maxHeadLookAngle = 35f;
    [SerializeField, Min(0.01f)] private float headLookSyncInterval = 0.05f;
    [SerializeField] private float headPitchMultiplier = 1f;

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

    // The owning player publishes camera pitch so remote clients can animate the head.
    private readonly NetworkVariable<float> synchronizedLookPitch = new NetworkVariable<float>(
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
    private float remoteLookPitch;
    private float lastSentLookPitch;
    private float nextLookPitchSyncTime;
    private Vector3 cameraHeadOffsetInPlayerSpace;
    private Vector3 cameraFollowVelocity;
    private Vector3 cameraInitialLocalPosition;
    private bool cameraFollowInitialized;

    private float yaw;
    private float pitch;
    private float verticalVelocity;
    private float nextLocalPushRequestTime;
    private float nextServerPushTime;

    private Vector3 pushVelocity;
    private Vector3 previousPosition;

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

        // Start from the prefab's placed rotation instead of snapping to zero yaw.
        yaw = transform.eulerAngles.y;

        if (playerCamera != null)
        {
            pitch = playerCamera.transform.localEulerAngles.x;
            if (pitch > 180f)
                pitch -= 360f;

            pitch = ClampAngle(pitch, MinPitch, MaxPitch);
        }

        isControlling = IsOwner;

        if (playerCamera != null)
        {
            playerCamera.enabled = IsOwner;

            if (IsOwner)
                LocalPlayerCamera = playerCamera;
        }

        if (playerAudioListener != null)
            playerAudioListener.enabled = IsOwner;

        if (playerAnimator != null)
        {
            playerAnimator.applyRootMotion = false;
            CacheAnimatorParameters();
            CacheHeadBone();
        }

        InitializeCameraFollow();

        danceSelection.OnValueChanged += OnDanceSelectionChanged;
        networkPlayerName.OnValueChanged += OnPlayerNameChanged;
        lobbyState.OnValueChanged += OnLobbyStateChanged;

        ApplyDanceSelection(danceSelection.Value);
        ApplyLobbyState(lobbyState.Value);
        ApplyPlayerName(networkPlayerName.Value.ToString());

        if (playerNameTag != null)
            playerNameTag.SetVisible(!IsOwner);

        previousPosition = transform.position;
        remoteLookPitch = synchronizedLookPitch.Value;

        if (IsOwner)
        {
            synchronizedLookPitch.Value = pitch;
            remoteLookPitch = pitch;
            lastSentLookPitch = pitch;
        }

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

    private void HandleOwnerInput()
    {
        HandleMovement();
        HandleLook();

        if (WasDancePressed(1))
            SelectDance(1);
        else if (WasDancePressed(2))
            SelectDance(2);
        else if (WasDancePressed(3))
            SelectDance(3);

        if (WasInteractPressed())
            TryInteract();

        if (WasPushPressed())
            RequestPush();
    }

    private bool IsUsingGamepad()
    {
#if ENABLE_INPUT_SYSTEM
        return Gamepad.current != null;
#else
        string[] joystickNames = Input.GetJoystickNames();
        return joystickNames != null && joystickNames.Length > 0;
#endif
    }

    private Vector2 ReadMoveInput()
    {
#if ENABLE_INPUT_SYSTEM
        if (Gamepad.current != null)
        {
            Vector2 stick = Gamepad.current.leftStick.ReadValue();
            if (stick.magnitude > controllerMoveDeadzone)
                return stick;
        }
#endif
        Vector2 keyboard = new Vector2(
            Input.GetAxisRaw("Horizontal"),
            Input.GetAxisRaw("Vertical")
        );
        return Vector2.ClampMagnitude(keyboard, 1f);
    }

    private Vector2 ReadLookInput()
    {
#if ENABLE_INPUT_SYSTEM
        if (Gamepad.current != null)
        {
            Vector2 stick = Gamepad.current.rightStick.ReadValue();
            if (stick.magnitude < controllerLookDeadzone)
                return Vector2.zero;

            return stick;
        }
#endif
        return new Vector2(
            Input.GetAxisRaw("Mouse X"),
            Input.GetAxisRaw("Mouse Y")
        );
    }

    private bool IsSprintHeld()
    {
#if ENABLE_INPUT_SYSTEM
        if (Gamepad.current != null && Gamepad.current.leftStickButton.isPressed)
            return true;
#endif
        return Input.GetKey(KeyCode.LeftShift);
    }

    private bool WasDancePressed(int dance)
    {
#if ENABLE_INPUT_SYSTEM
        if (Gamepad.current != null)
        {
            if (dance == 1 && Gamepad.current.dpad.left.wasPressedThisFrame) return true;
            if (dance == 2 && Gamepad.current.dpad.up.wasPressedThisFrame) return true;
            if (dance == 3 && Gamepad.current.dpad.right.wasPressedThisFrame) return true;
        }
#endif
        KeyCode key = dance == 1 ? KeyCode.Alpha1 : dance == 2 ? KeyCode.Alpha2 : KeyCode.Alpha3;
        return Input.GetKeyDown(key);
    }

    private bool WasInteractPressed()
    {
#if ENABLE_INPUT_SYSTEM
        if (Gamepad.current != null && Gamepad.current.buttonWest.wasPressedThisFrame)
            return true;
#endif
        return Input.GetKeyDown(interactKey);
    }

    private bool WasPushPressed()
    {
#if ENABLE_INPUT_SYSTEM
        if (Gamepad.current != null && Gamepad.current.buttonEast.wasPressedThisFrame)
            return true;
#endif
        return Input.GetKeyDown(pushKey);
    }

    private void HandleMovement()
    {
        if (movementController == null)
            return;

        Vector2 moveInput = ReadMoveInput();
        Vector3 inputDirection =
            transform.right * moveInput.x +
            transform.forward * moveInput.y;

        inputDirection = Vector3.ClampMagnitude(inputDirection, 1f);

        float currentSpeed = IsSprintHeld()
            ? SprintSpeed
            : MoveSpeed;

        Vector3 movement = inputDirection * currentSpeed;

        // Gravity is independent of walking and sprinting speed.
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

    private void HandleLook()
    {
        Vector2 lookInput = ReadLookInput();

        float lookSensitivity = IsUsingGamepad()
            ? controllerLookSensitivity * Time.deltaTime
            : LookSensitivity;

        yaw += lookInput.x * lookSensitivity;
        pitch -= lookInput.y * lookSensitivity;

        yaw = ClampAngle(yaw, MinYaw, MaxYaw);
        pitch = ClampAngle(pitch, MinPitch, MaxPitch);

        transform.rotation = Quaternion.Euler(0f, yaw, 0f);

        if (playerCamera != null)
        {
            // The camera is kept under the Player root, never under the animated
            // Head bone. It therefore follows player yaw but ignores head roll/nods.
            playerCamera.transform.localRotation = Quaternion.Euler(pitch, 0f, 0f);
        }

        PublishLookPitch();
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
            playerAnimator.SetBool(danceActiveHash, danceSelection.Value > 0);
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

        float targetSpeed = 0f;

        if (IsOwner && isControlling)
        {
            Vector2 moveInput = ReadMoveInput();
            if (moveInput.sqrMagnitude > controllerMoveDeadzone * controllerMoveDeadzone)
                targetSpeed = IsSprintHeld() ? 1f : 0.5f;
        }
        else
        {
            Vector3 displacement = transform.position - previousPosition;
            displacement.y = 0f;

            float worldSpeed = displacement.magnitude / Mathf.Max(Time.deltaTime, 0.0001f);
            float walkSpeed = Mathf.Max(0.1f, MoveSpeed);
            float runSpeed = Mathf.Max(walkSpeed + 0.1f, SprintSpeed);

            targetSpeed = worldSpeed < walkSpeed * 0.2f
                ? 0f
                : worldSpeed < (walkSpeed + runSpeed) * 0.5f
                    ? 0.5f
                    : 1f;
        }

        playerAnimator.SetFloat(movementSpeedHash, targetSpeed, 0.08f, Time.deltaTime);
        previousPosition = transform.position;
    }

    private void InitializeCameraFollow()
    {
        if (playerCamera == null)
            return;

        // Reparent camera to the Player root while preserving its current world pose.
        // This removes any imported head-bone rotation from the camera hierarchy.
        if (playerCamera.transform.parent != transform)
            playerCamera.transform.SetParent(transform, true);

        cameraInitialLocalPosition = playerCamera.transform.localPosition;

        if (headBone != null)
        {
            Vector3 headInPlayerSpace = transform.InverseTransformPoint(headBone.position);
            cameraHeadOffsetInPlayerSpace = cameraInitialLocalPosition - headInPlayerSpace;
        }

        cameraFollowInitialized = true;
    }

    private void UpdateCameraFollow()
    {
        if (!followHeadPosition || !cameraFollowInitialized ||
            playerCamera == null || headBone == null)
            return;

        Vector3 headInPlayerSpace = transform.InverseTransformPoint(headBone.position);
        Vector3 targetLocalPosition = headInPlayerSpace + cameraHeadOffsetInPlayerSpace;

        // Limit animation-driven camera movement to avoid large nods/bobs.
        Vector3 delta = targetLocalPosition - cameraInitialLocalPosition;
        if (delta.magnitude > maxHeadCameraOffset && delta.sqrMagnitude > 0.0001f)
            delta = delta.normalized * maxHeadCameraOffset;

        targetLocalPosition = cameraInitialLocalPosition + delta;

        playerCamera.transform.localPosition = Vector3.SmoothDamp(
            playerCamera.transform.localPosition,
            targetLocalPosition,
            ref cameraFollowVelocity,
            cameraFollowSmoothTime
        );
    }

    private void CacheAnimatorParameters()
    {
        hasDanceParameter = TryGetAnimatorParameter(
            danceIndexParameter,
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
        if (!animateHeadLook || playerAnimator == null)
            return;

        if (playerAnimator.avatar != null &&
            playerAnimator.avatar.isValid &&
            playerAnimator.avatar.isHuman)
        {
            headBone = playerAnimator.GetBoneTransform(HumanBodyBones.Head);
        }

        // Generic-rig fallback: look for a transform named "Head" or "head".
        if (headBone == null)
            headBone = FindChildByName(playerAnimator.transform, "Head");

        if (headBone == null)
        {
            Debug.LogWarning(
                "[PlayerNetwork] Head look is enabled, but no Humanoid Head bone or child named 'Head' was found.",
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

    private void PublishLookPitch()
    {
        if (!IsOwner || !IsSpawned)
            return;

        if (Time.unscaledTime < nextLookPitchSyncTime)
            return;

        if (Mathf.Abs(Mathf.DeltaAngle(lastSentLookPitch, pitch)) < 0.25f)
            return;

        synchronizedLookPitch.Value = pitch;
        lastSentLookPitch = pitch;
        nextLookPitchSyncTime = Time.unscaledTime + headLookSyncInterval;
    }

    private void LateUpdate()
    {
        UpdateCameraFollow();

        if (!animateHeadLook || playerAnimator == null || headBone == null)
            return;

        if (IsOwner)
        {
            remoteLookPitch = pitch;
        }
        else
        {
            remoteLookPitch = Mathf.LerpAngle(
                remoteLookPitch,
                synchronizedLookPitch.Value,
                1f - Mathf.Exp(-18f * Time.deltaTime)
            );
        }

        float headPitch = Mathf.Clamp(
            remoteLookPitch * headLookWeight * headPitchMultiplier,
            -maxHeadLookAngle,
            maxHeadLookAngle
        );

        // Animator evaluates its pose before LateUpdate, so this adds camera pitch
        // on top of the current animated head pose without changing the body.
        headBone.localRotation *= Quaternion.Euler(headPitch, 0f, 0f);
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
