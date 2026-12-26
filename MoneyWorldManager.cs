using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using Random = UnityEngine.Random;

/// <summary>
/// Host-authoritative dollar-bill gameplay.
/// Add this NetworkBehaviour to the same scene NetworkObject as MusicManager.
/// Bills are NetworkList records, not individual NetworkObjects. Clients render
/// each bill locally using the Host's deterministic trajectory parameters.
/// </summary>
[DisallowMultipleComponent]
[RequireComponent(typeof(NetworkObject))]
public sealed class MoneyWorldManager : NetworkBehaviour
{
    [Header("Scene References")]
    [Tooltip("Prefer the MusicManager on this same NetworkObject.")]
    [SerializeField] private MusicManager musicManager;
    [Tooltip("Place this empty Transform at the center of the playable floor. Its local X/Z define the drop area.")]
    [SerializeField] private Transform spawnArea;

    [Header("Bill Model and Textures")]
    [Tooltip("Assign USD_1_Curved.fbx from your imported assets. The same curved mesh is reused for every denomination.")]
    [SerializeField] private GameObject curvedBillModel;
    [SerializeField] private Material billMaterialTemplate;
    [SerializeField] private Texture2D oneDollarAtlas;
    [SerializeField] private Texture2D twoDollarAtlas;
    [SerializeField] private Texture2D fiveDollarAtlas;
    [SerializeField] private Texture2D tenDollarAtlas;
    [SerializeField] private Texture2D twentyDollarAtlas;

    [Header("Music Stop Spawn")]
    [SerializeField, Min(1)] private int billsPerMusicStop = 40;
    [SerializeField, Min(1)] private int maximumActiveBills = 120;
    [SerializeField] private Vector2 spawnAreaSize = new Vector2(12f, 8f);
    [SerializeField, Min(1f)] private float spawnHeight = 7f;
    [SerializeField, Min(0f)] private float groundOffset = 0.003f;
    [SerializeField, Min(0.1f)] private float minimumFallDuration = 3.2f;
    [SerializeField, Min(0.1f)] private float maximumFallDuration = 5.2f;
    [SerializeField, Min(0f)] private float spawnStartDelay = 0.18f;

    [Header("Rarity Weights")]
    [Tooltip("Weights are normalized automatically. Suggested distribution: $1 Common 55, $2 Common 30, $5 Rare 10, $10 Epic 4, $20 Legendary 1.")]
    [SerializeField, Min(0)] private int oneDollarWeight = 55;
    [SerializeField, Min(0)] private int twoDollarWeight = 30;
    [SerializeField, Min(0)] private int fiveDollarWeight = 10;
    [SerializeField, Min(0)] private int tenDollarWeight = 4;
    [SerializeField, Min(0)] private int twentyDollarWeight = 1;

    [Header("Collection")]
    [SerializeField, Min(0.1f)] private float pickupRadius = 1.05f;
    [SerializeField, Min(0.1f)] private float maximumPickupHeightDifference = 2.2f;
    [SerializeField, Min(0.02f)] private float localPickupScanInterval = 0.08f;
    [SerializeField, Min(0.05f)] private float rejectedRequestRetryDelay = 0.65f;

    [Header("Running Scatter")]
    [SerializeField] private bool runningPlayersScatterBills = true;
    [SerializeField, Min(0.05f)] private float scatterCheckInterval = 0.12f;
    [SerializeField, Min(0.1f)] private float scatterRadius = 0.95f;
    [SerializeField, Range(0f, 1f)] private float scatterChance = 0.42f;
    [SerializeField, Min(1)] private int maximumScatterPerPlayerCheck = 2;
    [SerializeField] private Vector2 scatterDistance = new Vector2(0.45f, 1.25f);
    [SerializeField] private Vector2 scatterDuration = new Vector2(0.55f, 0.9f);
    [SerializeField, Min(0.05f)] private float scatterPlayerCooldown = 0.55f;

    [Header("Bill Animation")]
    [SerializeField, Range(0f, 0.1f)] private float bendStrength = 0.026f;
    [SerializeField, Range(0f, 2f)] private float flutterStrength = 1f;
    [SerializeField, Range(0f, 1f)] private float sidewaysDrift = 0.22f;
    [SerializeField, Min(0.05f)] private float scatterArcHeight = 0.65f;
    [SerializeField, Min(0f)] private float billGroundLift = 0.002f;

    [Header("Testing and Diagnostics")]
    [SerializeField] private bool spawnTestDropOnNetworkSpawn;
    [SerializeField] private bool logMoneyEvents = true;

    // NetworkList owns NativeList allocations. Unity forbids constructing it
    // in a MonoBehaviour field initializer, so it is created in Awake instead.
    private NetworkList<MoneyBillNetworkData> billStates;

    private static readonly int[] DenominationValues = { 1, 2, 5, 10, 20 };

    private readonly Dictionary<uint, MoneyBillVisual> billVisuals =
        new Dictionary<uint, MoneyBillVisual>();
    private readonly Stack<MoneyBillVisual> inactiveVisuals =
        new Stack<MoneyBillVisual>();
    private readonly Dictionary<uint, float> pendingCollectionRequests =
        new Dictionary<uint, float>();
    private readonly Dictionary<ulong, double> nextScatterTimeByPlayer =
        new Dictionary<ulong, double>();

    private readonly List<uint> staleBillIds = new List<uint>();
    private readonly Material[] denominationMaterials = new Material[5];

    private Transform visualRoot;
    private MoneyVFXPool vfxPool;
    private MoneyWalletHUD walletHUD;
    private PlayerNetwork localPlayer;
    private uint nextBillId = 1;
    private bool wasMusicPlaying;
    private bool warnedMissingModel;
    private bool warnedMissingMusic;
    private double nextScatterCheckTime;
    private double nextLocalPickupScanTime;
    private bool visualAssetsReady;
    private bool billVisualsDirty;
    private float nextPlayerLookupTime;

    public int ActiveBillCount => billStates != null ? billStates.Count : 0;

    private void Awake()
    {
        if (billStates == null)
        {
            billStates = new NetworkList<MoneyBillNetworkData>(
                null,
                NetworkVariableReadPermission.Everyone,
                NetworkVariableWritePermission.Server
            );
        }
    }

    public override void OnNetworkSpawn()
    {
        if (IsServer)
        {
            billStates.Clear();
            nextBillId = 1;
        }

        billStates.OnListChanged += OnBillListChanged;

        if (musicManager == null)
            musicManager = GetComponent<MusicManager>();

        if (musicManager == null)
            musicManager = FindObjectOfType<MusicManager>();

        if (musicManager != null)
            wasMusicPlaying = musicManager.IsRoundMusicActive && musicManager.IsMusicPlaying;
        else
        {
            Debug.LogWarning("[MoneyWorldManager] No MusicManager was found. Money can still be spawned with the component context menu.", this);
            warnedMissingMusic = true;
        }

        if (spawnArea == null)
            spawnArea = transform;

        EnsureLocalSystems();
        PlayerNetwork.LocalPlayerSpawned += OnLocalPlayerSpawned;
        PlayerNetwork.LocalPlayerDespawned += OnLocalPlayerDespawned;
        TryFindLocalPlayer();
        ReconcileBillVisuals();
        billVisualsDirty = false;

        if (IsServer && spawnTestDropOnNetworkSpawn)
            SpawnMoneyDrop();
    }

    private void EnsureLocalSystems()
    {
        if (GetComponent<MoneyVFXPool>() == null)
            vfxPool = gameObject.AddComponent<MoneyVFXPool>();
        else
            vfxPool = GetComponent<MoneyVFXPool>();

        if (GetComponent<MoneyWalletHUD>() == null)
            walletHUD = gameObject.AddComponent<MoneyWalletHUD>();
        else
            walletHUD = GetComponent<MoneyWalletHUD>();
    }

    private void Update()
    {
        if (!IsSpawned)
            return;

        if (localPlayer == null && Time.unscaledTime >= nextPlayerLookupTime)
        {
            nextPlayerLookupTime = Time.unscaledTime + 0.5f;
            TryFindLocalPlayer();
        }

        if (IsServer)
        {
            CheckMusicStop();
            UpdateRunningScatter();
        }

        if (billVisualsDirty)
        {
            billVisualsDirty = false;
            ReconcileBillVisuals();
        }

        double serverTime = GetServerTime();
        RenderBillVisuals(serverTime);

        if (IsClient)
            UpdateLocalCollectionRequests(serverTime);
    }

    private double GetServerTime()
    {
        NetworkManager manager = NetworkManager.Singleton;
        return manager != null ? manager.ServerTime.Time : Time.time;
    }

    private void CheckMusicStop()
    {
        if (musicManager == null)
        {
            if (!warnedMissingMusic)
            {
                warnedMissingMusic = true;
                Debug.LogWarning("[MoneyWorldManager] MusicManager reference is missing; assign it in the Inspector.", this);
            }
            return;
        }

        bool playing = musicManager.IsRoundMusicActive && musicManager.IsMusicPlaying;

        if (playing)
        {
            wasMusicPlaying = true;
            return;
        }

        if (wasMusicPlaying && musicManager.IsRoundMusicActive)
        {
            wasMusicPlaying = false;
            SpawnMoneyDrop();
        }
        else if (!musicManager.IsRoundMusicActive)
        {
            wasMusicPlaying = false;
        }
    }

    [ContextMenu("Spawn Test Money Drop (Host Only)")]
    public void SpawnTestMoneyDrop()
    {
        if (!IsSpawned || !IsServer)
        {
            Debug.LogWarning("[MoneyWorldManager] A test drop can only be spawned while this object is network-spawned on the Host.", this);
            return;
        }

        SpawnMoneyDrop();
    }

    public void SpawnMoneyDrop()
    {
        if (!IsServer || !IsSpawned)
            return;

        EnsureBillMaterials();
        if (curvedBillModel == null)
        {
            if (!warnedMissingModel)
            {
                warnedMissingModel = true;
                Debug.LogError(
                    "[MoneyWorldManager] Assign USD_1_Curved.fbx to Curved Bill Model, or place it at Assets/Resources/Money/USD_1_Curved.fbx.",
                    this
                );
            }
        }

        int count = Mathf.Clamp(billsPerMusicStop, 1, Mathf.Max(1, maximumActiveBills));
        for (int i = 0; i < count; i++)
        {
            while (billStates.Count >= maximumActiveBills)
                billStates.RemoveAt(0);

            int denominationIndex = RollDenominationIndex();
            Vector3 landingPosition = GetRandomLandingPosition();
            Vector3 spawnPosition = landingPosition
                + Vector3.up * Random.Range(spawnHeight * 0.8f, spawnHeight * 1.25f)
                + new Vector3(Random.Range(-0.45f, 0.45f), 0f, Random.Range(-0.45f, 0.45f));

            MoneyBillNetworkData data = new MoneyBillNetworkData
            {
                id = nextBillId++,
                denominationIndex = (byte)denominationIndex,
                startPosition = spawnPosition,
                endPosition = landingPosition,
                startServerTime = GetServerTime() + spawnStartDelay,
                duration = Random.Range(
                    Mathf.Min(minimumFallDuration, maximumFallDuration),
                    Mathf.Max(minimumFallDuration, maximumFallDuration)
                ),
                startYaw = Random.Range(0f, 360f),
                endYaw = Random.Range(0f, 360f),
                seed = (uint)Random.Range(1, int.MaxValue),
                isScatterFlight = false,
                hasScattered = false
            };

            billStates.Add(data);
        }

        Vector3 effectPosition = spawnArea != null ? spawnArea.position : transform.position;
        PlaySpawnEffectClientRpc(effectPosition);

        if (logMoneyEvents)
        {
            Debug.Log(
                "[MoneyWorldManager] Spawned " + count +
                " bills. Active total: " + billStates.Count + ".",
                this
            );
        }
    }

    private Vector3 GetRandomLandingPosition()
    {
        Transform area = spawnArea != null ? spawnArea : transform;
        Vector3 localOffset = new Vector3(
            Random.Range(-Mathf.Abs(spawnAreaSize.x) * 0.5f, Mathf.Abs(spawnAreaSize.x) * 0.5f),
            0f,
            Random.Range(-Mathf.Abs(spawnAreaSize.y) * 0.5f, Mathf.Abs(spawnAreaSize.y) * 0.5f)
        );

        Vector3 position = area.TransformPoint(localOffset);
        position.y = area.position.y + groundOffset;
        return position;
    }

    private int RollDenominationIndex()
    {
        // Avoid allocating a temporary weights array for every bill in a drop.
        int one = Mathf.Max(0, oneDollarWeight);
        int two = Mathf.Max(0, twoDollarWeight);
        int five = Mathf.Max(0, fiveDollarWeight);
        int ten = Mathf.Max(0, tenDollarWeight);
        int twenty = Mathf.Max(0, twentyDollarWeight);
        int total = one + two + five + ten + twenty;

        if (total <= 0)
            return 0;

        int roll = Random.Range(0, total);
        if ((roll -= one) < 0) return 0;
        if ((roll -= two) < 0) return 1;
        if ((roll -= five) < 0) return 2;
        if ((roll -= ten) < 0) return 3;
        return 4;
    }

    private void UpdateRunningScatter()
    {
        if (!runningPlayersScatterBills || billStates.Count == 0)
            return;

        double now = GetServerTime();
        if (now < nextScatterCheckTime)
            return;

        nextScatterCheckTime = now + scatterCheckInterval;

        NetworkManager manager = NetworkManager.Singleton;
        if (manager == null)
            return;

        for (int clientIndex = 0; clientIndex < manager.ConnectedClientsList.Count; clientIndex++)
        {
            NetworkClient client = manager.ConnectedClientsList[clientIndex];
            if (client == null || client.PlayerObject == null)
                continue;

            PlayerNetwork player = client.PlayerObject.GetComponent<PlayerNetwork>();
            if (player == null || !player.IsRunning || player.IsInLobby)
                continue;

            if (nextScatterTimeByPlayer.TryGetValue(player.OwnerClientId, out double nextTime) &&
                now < nextTime)
                continue;

            int scattered = 0;
            Vector3 playerPosition = player.transform.position;

            for (int i = 0; i < billStates.Count; i++)
            {
                MoneyBillNetworkData data = billStates[i];
                if (data.hasScattered || now < data.startServerTime + data.duration)
                    continue;

                float dx = playerPosition.x - data.endPosition.x;
                float dz = playerPosition.z - data.endPosition.z;
                if (dx * dx + dz * dz > scatterRadius * scatterRadius)
                    continue;

                if (Random.value > scatterChance)
                    continue;

                float angle = Random.Range(0f, Mathf.PI * 2f);
                float distance = Random.Range(
                    Mathf.Min(scatterDistance.x, scatterDistance.y),
                    Mathf.Max(scatterDistance.x, scatterDistance.y)
                );

                Vector3 newLanding = data.endPosition + new Vector3(
                    Mathf.Cos(angle) * distance,
                    0f,
                    Mathf.Sin(angle) * distance
                );

                data.startPosition = data.endPosition;
                data.endPosition = newLanding;
                data.startServerTime = now + 0.02d;
                data.duration = Random.Range(
                    Mathf.Min(scatterDuration.x, scatterDuration.y),
                    Mathf.Max(scatterDuration.x, scatterDuration.y)
                );
                data.startYaw = data.endYaw;
                data.endYaw = Random.Range(0f, 360f);
                data.seed = (uint)Random.Range(1, int.MaxValue);
                data.isScatterFlight = true;
                data.hasScattered = true;
                billStates[i] = data;

                PlayScatterEffectClientRpc(data.startPosition);
                scattered++;

                if (scattered >= maximumScatterPerPlayerCheck)
                    break;
            }

            if (scattered > 0)
                nextScatterTimeByPlayer[player.OwnerClientId] = now + scatterPlayerCooldown;
        }
    }

    private void UpdateLocalCollectionRequests(double serverTime)
    {
        if (localPlayer == null || !localPlayer.IsSpawned || localPlayer.IsInLobby ||
            billStates.Count == 0 || Time.unscaledTime < nextLocalPickupScanTime)
            return;

        nextLocalPickupScanTime = Time.unscaledTime + localPickupScanInterval;

        Vector3 playerPosition = localPlayer.transform.position;
        float radiusSquared = pickupRadius * pickupRadius;
        int requestsThisScan = 0;

        for (int i = 0; i < billStates.Count; i++)
        {
            MoneyBillNetworkData data = billStates[i];
            if (serverTime < data.startServerTime + data.duration)
                continue;

            Vector3 billPosition = data.endPosition;
            float dx = playerPosition.x - billPosition.x;
            float dz = playerPosition.z - billPosition.z;

            if (dx * dx + dz * dz > radiusSquared ||
                Mathf.Abs(playerPosition.y - billPosition.y) > maximumPickupHeightDifference)
                continue;

            if (pendingCollectionRequests.TryGetValue(data.id, out float retryAt) &&
                Time.unscaledTime < retryAt)
                continue;

            pendingCollectionRequests[data.id] =
                Time.unscaledTime + rejectedRequestRetryDelay;

            if (IsServer)
            {
                TryCollectOnServer(data.id, NetworkManager.Singleton.LocalClientId);
                break; // Server-side removal changes the list indices.
            }

            RequestCollectServerRpc(data.id);
            requestsThisScan++;
            if (requestsThisScan >= 3)
                break;
        }
    }

    [ServerRpc(RequireOwnership = false)]
    private void RequestCollectServerRpc(
        uint billId,
        ServerRpcParams rpcParams = default)
    {
        TryCollectOnServer(billId, rpcParams.Receive.SenderClientId);
    }

    private void TryCollectOnServer(uint billId, ulong senderClientId)
    {
        if (!IsServer)
            return;

        double now = GetServerTime();
        NetworkManager manager = NetworkManager.Singleton;
        if (manager == null ||
            !manager.ConnectedClients.TryGetValue(senderClientId, out NetworkClient client) ||
            client == null ||
            client.PlayerObject == null)
            return;

        PlayerNetwork player = client.PlayerObject.GetComponent<PlayerNetwork>();
        if (player == null || !player.IsSpawned || player.IsInLobby)
            return;

        int billIndex = FindBillIndex(billId);
        if (billIndex < 0)
            return;

        MoneyBillNetworkData data = billStates[billIndex];
        if (now < data.startServerTime + data.duration)
            return;

        Vector3 playerPosition = player.transform.position;
        float dx = playerPosition.x - data.endPosition.x;
        float dz = playerPosition.z - data.endPosition.z;

        if (dx * dx + dz * dz > pickupRadius * pickupRadius ||
            Mathf.Abs(playerPosition.y - data.endPosition.y) > maximumPickupHeightDifference)
            return;

        int value = DenominationValues[Mathf.Clamp(data.denominationIndex, 0, DenominationValues.Length - 1)];

        // The ServerRpc executes sequentially on the Host. Award only after all
        // checks pass, then remove the ID so competing requests cannot win it.
        if (!player.AddMoneyFromServer(value))
            return;

        billStates.RemoveAt(billIndex);
        player.PlayMoneyPickupAnimationFromServer();
        PlayPickupEffectClientRpc(data.endPosition, data.denominationIndex);

        if (logMoneyEvents)
            Debug.Log("[MoneyWorldManager] " + player.PlayerDisplayName + " collected $" + value + ".", this);
    }

    private int FindBillIndex(uint billId)
    {
        for (int i = 0; i < billStates.Count; i++)
        {
            if (billStates[i].id == billId)
                return i;
        }

        return -1;
    }

    [ClientRpc]
    private void PlaySpawnEffectClientRpc(Vector3 position)
    {
        if (vfxPool == null)
            vfxPool = GetComponent<MoneyVFXPool>();

        if (vfxPool != null)
            vfxPool.PlaySpawn(position);
    }

    [ClientRpc]
    private void PlayPickupEffectClientRpc(Vector3 position, byte denominationIndex)
    {
        if (vfxPool == null)
            vfxPool = GetComponent<MoneyVFXPool>();

        if (vfxPool != null)
            vfxPool.PlayPickup(position, denominationIndex);
    }

    [ClientRpc]
    private void PlayScatterEffectClientRpc(Vector3 position)
    {
        if (vfxPool == null)
            vfxPool = GetComponent<MoneyVFXPool>();

        if (vfxPool != null)
            vfxPool.PlayScatter(position);
    }

    private void OnBillListChanged(NetworkListEvent<MoneyBillNetworkData> change)
    {
        // NetworkList batches can contain dozens of operations from one drop.
        // Reconcile once per render frame instead of rebuilding after every entry.
        billVisualsDirty = true;
    }

    private void ReconcileBillVisuals()
    {
        EnsureBillMaterials();

        if (visualRoot == null)
        {
            GameObject root = new GameObject("Money Bill Visuals");
            visualRoot = root.transform;
            visualRoot.position = Vector3.zero;
            visualRoot.rotation = Quaternion.identity;
        }

        staleBillIds.Clear();

        for (int i = 0; i < billStates.Count; i++)
        {
            MoneyBillNetworkData data = billStates[i];

            if (billVisuals.TryGetValue(data.id, out MoneyBillVisual existing))
            {
                existing.SetData(data);
                continue;
            }

            MoneyBillVisual visual = GetPooledVisual(data);
            if (visual != null)
                billVisuals[data.id] = visual;
        }

        foreach (KeyValuePair<uint, MoneyBillVisual> entry in billVisuals)
        {
            if (FindBillIndex(entry.Key) < 0)
                staleBillIds.Add(entry.Key);
        }

        for (int i = 0; i < staleBillIds.Count; i++)
            RecycleVisual(staleBillIds[i]);
    }

    private MoneyBillVisual GetPooledVisual(MoneyBillNetworkData data)
    {
        if (curvedBillModel == null)
            return null;

        int denominationIndex = Mathf.Clamp(data.denominationIndex, 0, denominationMaterials.Length - 1);
        Material material = denominationMaterials[denominationIndex];

        MoneyBillVisual visual;
        if (inactiveVisuals.Count > 0)
        {
            visual = inactiveVisuals.Pop();
            visual.gameObject.SetActive(true);
            visual.SetMaterial(material);
        }
        else
        {
            GameObject visualObject = new GameObject("MoneyBill_" + data.id);
            visualObject.transform.SetParent(visualRoot, false);
            visual = visualObject.AddComponent<MoneyBillVisual>();

            if (!visual.Initialize(curvedBillModel, material))
            {
                Destroy(visualObject);
                return null;
            }
        }

        visual.SetAnimationSettings(
            bendStrength,
            flutterStrength,
            sidewaysDrift,
            scatterArcHeight
        );
        visual.SetGroundLift(billGroundLift);
        visual.SetData(data);
        return visual;
    }

    private void RecycleVisual(uint billId)
    {
        if (!billVisuals.TryGetValue(billId, out MoneyBillVisual visual))
            return;

        billVisuals.Remove(billId);
        pendingCollectionRequests.Remove(billId);

        if (visual != null)
        {
            visual.gameObject.SetActive(false);
            inactiveVisuals.Push(visual);
        }
    }

    private void RenderBillVisuals(double serverTime)
    {
        foreach (KeyValuePair<uint, MoneyBillVisual> entry in billVisuals)
        {
            MoneyBillVisual visual = entry.Value;
            if (visual == null)
                continue;

            if (visual.Render(serverTime) && vfxPool != null)
                vfxPool.PlayLanding(visual.GroundPosition);
        }
    }

    private void EnsureBillMaterials()
    {
        if (visualAssetsReady)
            return;

        if (curvedBillModel == null)
            curvedBillModel = Resources.Load<GameObject>("Money/USD_1_Curved");

        if (oneDollarAtlas == null)
            oneDollarAtlas = Resources.Load<Texture2D>("Money/USD_1_Atlas");
        if (twoDollarAtlas == null)
            twoDollarAtlas = Resources.Load<Texture2D>("Money/USD_2_Atlas");
        if (fiveDollarAtlas == null)
            fiveDollarAtlas = Resources.Load<Texture2D>("Money/USD_5_Atlas");
        if (tenDollarAtlas == null)
            tenDollarAtlas = Resources.Load<Texture2D>("Money/USD_10_Atlas");
        if (twentyDollarAtlas == null)
            twentyDollarAtlas = Resources.Load<Texture2D>("Money/USD_20_Atlas");

        if (billMaterialTemplate == null && curvedBillModel != null)
        {
            Renderer sourceRenderer = curvedBillModel.GetComponentInChildren<Renderer>(true);
            if (sourceRenderer != null && sourceRenderer.sharedMaterial != null)
                billMaterialTemplate = sourceRenderer.sharedMaterial;
        }

        Shader shader = Shader.Find("Universal Render Pipeline/Lit");
        if (shader == null)
            shader = Shader.Find("Standard");
        if (shader == null)
            shader = Shader.Find("Unlit/Texture");

        Texture2D[] atlases =
        {
            oneDollarAtlas,
            twoDollarAtlas,
            fiveDollarAtlas,
            tenDollarAtlas,
            twentyDollarAtlas
        };

        for (int i = 0; i < denominationMaterials.Length; i++)
        {
            if (denominationMaterials[i] != null)
                continue;

            Material material = billMaterialTemplate != null
                ? new Material(billMaterialTemplate)
                : shader != null ? new Material(shader) : null;

            if (material == null)
                continue;

            material.name = "MoneyBill_Material_" + DenominationValues[i];
            material.enableInstancing = true;

            if (atlases[i] != null)
            {
                material.mainTexture = atlases[i];
                if (material.HasProperty("_BaseMap"))
                    material.SetTexture("_BaseMap", atlases[i]);
                if (material.HasProperty("_MainTex"))
                    material.SetTexture("_MainTex", atlases[i]);
            }

            if (material.HasProperty("_Cull"))
                material.SetFloat("_Cull", 0f);

            denominationMaterials[i] = material;
        }

        visualAssetsReady = curvedBillModel != null;
    }

    private void OnLocalPlayerSpawned(PlayerNetwork player)
    {
        if (player != null && player.IsOwner)
            localPlayer = player;
    }

    private void OnLocalPlayerDespawned(PlayerNetwork player)
    {
        if (localPlayer == player)
            localPlayer = null;
    }

    private void TryFindLocalPlayer()
    {
        PlayerNetwork[] players = FindObjectsOfType<PlayerNetwork>();
        for (int i = 0; i < players.Length; i++)
        {
            if (players[i] != null && players[i].IsSpawned && players[i].IsOwner)
            {
                localPlayer = players[i];
                return;
            }
        }
    }

    public override void OnNetworkDespawn()
    {
        if (billStates != null)
            billStates.OnListChanged -= OnBillListChanged;
        PlayerNetwork.LocalPlayerSpawned -= OnLocalPlayerSpawned;
        PlayerNetwork.LocalPlayerDespawned -= OnLocalPlayerDespawned;

        foreach (KeyValuePair<uint, MoneyBillVisual> entry in billVisuals)
        {
            if (entry.Value != null)
                Destroy(entry.Value.gameObject);
        }

        foreach (MoneyBillVisual visual in inactiveVisuals)
        {
            if (visual != null)
                Destroy(visual.gameObject);
        }

        billVisuals.Clear();
        inactiveVisuals.Clear();
        pendingCollectionRequests.Clear();

        if (visualRoot != null)
            Destroy(visualRoot.gameObject);

        for (int i = 0; i < denominationMaterials.Length; i++)
        {
            if (denominationMaterials[i] != null)
                Destroy(denominationMaterials[i]);
            denominationMaterials[i] = null;
        }

        visualAssetsReady = false;
        billVisualsDirty = false;
        localPlayer = null;
    }

    private void OnValidate()
    {
        billsPerMusicStop = Mathf.Max(1, billsPerMusicStop);
        maximumActiveBills = Mathf.Max(billsPerMusicStop, maximumActiveBills);
        minimumFallDuration = Mathf.Max(0.1f, minimumFallDuration);
        maximumFallDuration = Mathf.Max(minimumFallDuration, maximumFallDuration);
        pickupRadius = Mathf.Max(0.1f, pickupRadius);
        scatterCheckInterval = Mathf.Max(0.05f, scatterCheckInterval);
    }
}
