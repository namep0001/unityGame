using UnityEngine;
using UnityEngine.UI;

public class MainMenuUI : MonoBehaviour
{
    [Header("Panels")]
    [SerializeField] private GameObject mainMenuPanel;
    [SerializeField] private GameObject networkManagerUIPanel;
    [SerializeField] private GameObject creditsPanel;

    [Header("Main Menu Buttons")]
    [SerializeField] private Button playButton;
    [SerializeField] private Button creditsButton;
    [SerializeField] private Button exitButton;

    [Header("Back Buttons")]
    [SerializeField] private Button networkBackButton;
    [SerializeField] private Button creditsBackButton;

    private void Awake()
    {
        if (playButton != null)
            playButton.onClick.AddListener(OpenMultiplayer);

        if (creditsButton != null)
            creditsButton.onClick.AddListener(OpenCredits);

        if (exitButton != null)
            exitButton.onClick.AddListener(ExitGame);

        if (networkBackButton != null)
            networkBackButton.onClick.AddListener(BackToMainMenu);

        if (creditsBackButton != null)
            creditsBackButton.onClick.AddListener(BackToMainMenu);

        ShowMainMenu();
    }

    private void OnDestroy()
    {
        if (playButton != null)
            playButton.onClick.RemoveListener(OpenMultiplayer);

        if (creditsButton != null)
            creditsButton.onClick.RemoveListener(OpenCredits);

        if (exitButton != null)
            exitButton.onClick.RemoveListener(ExitGame);

        if (networkBackButton != null)
            networkBackButton.onClick.RemoveListener(BackToMainMenu);

        if (creditsBackButton != null)
            creditsBackButton.onClick.RemoveListener(BackToMainMenu);
    }

    // PLAY: hide the main menu panel and show the multiplayer panel.
    public void OpenMultiplayer()
    {
        SetPanels(
            mainMenuVisible: false,
            multiplayerVisible: true,
            creditsVisible: false
        );
    }

    // CREDITS: hide the main menu panel and show the credits panel.
    public void OpenCredits()
    {
        SetPanels(
            mainMenuVisible: false,
            multiplayerVisible: false,
            creditsVisible: true
        );
    }

    // Both Back buttons return to the main menu.
    public void BackToMainMenu()
    {
        ShowMainMenu();
    }

    public void ShowMainMenu()
    {
        SetPanels(
            mainMenuVisible: true,
            multiplayerVisible: false,
            creditsVisible: false
        );
    }

    private void SetPanels(
        bool mainMenuVisible,
        bool multiplayerVisible,
        bool creditsVisible)
    {
        SetPanelVisible(mainMenuPanel, mainMenuVisible);
        SetPanelVisible(networkManagerUIPanel, multiplayerVisible);
        SetPanelVisible(creditsPanel, creditsVisible);
    }

    private void SetPanelVisible(GameObject panel, bool visible)
    {
        if (panel != null)
            panel.SetActive(visible);
    }

    // Quit the build, or stop Play Mode when running in the Unity Editor.
    public void ExitGame()
    {
        Debug.Log("[Main Menu] Exit requested.");

#if UNITY_EDITOR
        UnityEditor.EditorApplication.isPlaying = false;
#else
        Application.Quit();
#endif
    }
}
