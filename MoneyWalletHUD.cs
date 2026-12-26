using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Creates a small local cash display and binds it to the local PlayerNetwork wallet.
/// No network object or UI replication is required; the balance itself is replicated.
/// </summary>
[DisallowMultipleComponent]
public sealed class MoneyWalletHUD : MonoBehaviour
{
    [Header("Optional custom UI")]
    [SerializeField] private TextMeshProUGUI amountLabel;
    [SerializeField] private bool createDefaultHUD = true;
    [SerializeField] private Vector2 topLeftOffset = new Vector2(26f, -26f);

    private PlayerNetwork localPlayer;
    private GameObject generatedCanvas;
    private TextMeshProUGUI generatedAmountLabel;

    private void OnEnable()
    {
        PlayerNetwork.LocalPlayerSpawned += OnLocalPlayerSpawned;
        PlayerNetwork.LocalPlayerDespawned += OnLocalPlayerDespawned;
        TryFindLocalPlayer();
        EnsureUI();
        Refresh();
    }

    private void OnDisable()
    {
        PlayerNetwork.LocalPlayerSpawned -= OnLocalPlayerSpawned;
        PlayerNetwork.LocalPlayerDespawned -= OnLocalPlayerDespawned;
        UnbindPlayer();
    }

    private void OnLocalPlayerSpawned(PlayerNetwork player)
    {
        if (player != null && player.IsOwner)
            BindPlayer(player);
    }

    private void OnLocalPlayerDespawned(PlayerNetwork player)
    {
        if (player == localPlayer)
        {
            UnbindPlayer();
            Refresh();
        }
    }

    private void TryFindLocalPlayer()
    {
        if (localPlayer != null)
            return;

        PlayerNetwork[] players = FindObjectsOfType<PlayerNetwork>();
        for (int i = 0; i < players.Length; i++)
        {
            if (players[i] != null && players[i].IsSpawned && players[i].IsOwner)
            {
                BindPlayer(players[i]);
                return;
            }
        }
    }

    private void BindPlayer(PlayerNetwork player)
    {
        if (localPlayer == player)
        {
            Refresh();
            return;
        }

        UnbindPlayer();
        localPlayer = player;

        if (localPlayer != null)
        {
            localPlayer.MoneyBalanceChanged += OnMoneyBalanceChanged;
            Refresh();
        }
    }

    private void UnbindPlayer()
    {
        if (localPlayer != null)
            localPlayer.MoneyBalanceChanged -= OnMoneyBalanceChanged;

        localPlayer = null;
    }

    private void OnMoneyBalanceChanged(int previousValue, int newValue)
    {
        Refresh();
    }

    private void EnsureUI()
    {
        if (amountLabel != null || !createDefaultHUD)
            return;

        if (generatedCanvas != null)
            return;

        generatedCanvas = new GameObject(
            "Money HUD Canvas",
            typeof(RectTransform),
            typeof(Canvas),
            typeof(CanvasScaler),
            typeof(GraphicRaycaster)
        );

        Canvas canvas = generatedCanvas.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 50;

        CanvasScaler scaler = generatedCanvas.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 0.5f;

        GameObject panelObject = new GameObject(
            "Cash Panel",
            typeof(RectTransform),
            typeof(Image)
        );
        panelObject.transform.SetParent(generatedCanvas.transform, false);

        RectTransform panelRect = panelObject.GetComponent<RectTransform>();
        panelRect.anchorMin = new Vector2(0f, 1f);
        panelRect.anchorMax = new Vector2(0f, 1f);
        panelRect.pivot = new Vector2(0f, 1f);
        panelRect.anchoredPosition = topLeftOffset;
        panelRect.sizeDelta = new Vector2(244f, 82f);

        Image panelImage = panelObject.GetComponent<Image>();
        panelImage.color = new Color32(9, 38, 25, 224);

        GameObject accentObject = new GameObject(
            "Green Accent",
            typeof(RectTransform),
            typeof(Image)
        );
        accentObject.transform.SetParent(panelObject.transform, false);
        RectTransform accentRect = accentObject.GetComponent<RectTransform>();
        accentRect.anchorMin = new Vector2(0f, 0f);
        accentRect.anchorMax = new Vector2(0f, 1f);
        accentRect.pivot = new Vector2(0f, 0.5f);
        accentRect.sizeDelta = new Vector2(5f, 0f);
        accentRect.anchoredPosition = Vector2.zero;
        accentObject.GetComponent<Image>().color = new Color32(69, 220, 112, 255);

        GameObject titleObject = new GameObject(
            "Cash Label",
            typeof(RectTransform),
            typeof(TextMeshProUGUI)
        );
        titleObject.transform.SetParent(panelObject.transform, false);
        RectTransform titleRect = titleObject.GetComponent<RectTransform>();
        titleRect.anchorMin = new Vector2(0f, 1f);
        titleRect.anchorMax = new Vector2(1f, 1f);
        titleRect.pivot = new Vector2(0f, 1f);
        titleRect.offsetMin = new Vector2(20f, -29f);
        titleRect.offsetMax = new Vector2(-14f, -7f);

        TextMeshProUGUI title = titleObject.GetComponent<TextMeshProUGUI>();
        title.text = "CASH";
        title.fontSize = 13f;
        title.characterSpacing = 2f;
        title.color = new Color32(160, 205, 174, 255);
        title.fontStyle = FontStyles.Bold;
        ApplyDefaultFont(title);

        GameObject amountObject = new GameObject(
            "Cash Amount",
            typeof(RectTransform),
            typeof(TextMeshProUGUI),
            typeof(Shadow)
        );
        amountObject.transform.SetParent(panelObject.transform, false);
        RectTransform amountRect = amountObject.GetComponent<RectTransform>();
        amountRect.anchorMin = new Vector2(0f, 0f);
        amountRect.anchorMax = new Vector2(1f, 1f);
        amountRect.offsetMin = new Vector2(19f, 9f);
        amountRect.offsetMax = new Vector2(-12f, -27f);

        generatedAmountLabel = amountObject.GetComponent<TextMeshProUGUI>();
        generatedAmountLabel.text = "$0";
        generatedAmountLabel.fontSize = 34f;
        generatedAmountLabel.fontStyle = FontStyles.Bold;
        generatedAmountLabel.color = new Color32(117, 255, 157, 255);
        generatedAmountLabel.alignment = TextAlignmentOptions.MidlineLeft;
        generatedAmountLabel.enableAutoSizing = true;
        generatedAmountLabel.fontSizeMin = 22f;
        generatedAmountLabel.fontSizeMax = 36f;
        ApplyDefaultFont(generatedAmountLabel);

        Shadow shadow = amountObject.GetComponent<Shadow>();
        shadow.effectColor = new Color(0f, 0f, 0f, 0.65f);
        shadow.effectDistance = new Vector2(1.5f, -1.5f);

        amountLabel = generatedAmountLabel;
    }

    private static void ApplyDefaultFont(TMP_Text text)
    {
        if (text == null)
            return;

        TMP_FontAsset font = TMP_Settings.defaultFontAsset;
        if (font == null)
            font = Resources.Load<TMP_FontAsset>("Fonts & Materials/LiberationSans SDF");

        if (font != null)
            text.font = font;
    }

    private void Refresh()
    {
        if (amountLabel == null)
            amountLabel = generatedAmountLabel;

        if (amountLabel == null)
            return;

        int balance = localPlayer != null ? localPlayer.MoneyBalance : 0;
        amountLabel.text = "$" + balance.ToString("N0");
    }

    private void OnDestroy()
    {
        if (generatedCanvas != null)
            Destroy(generatedCanvas);
    }
}
