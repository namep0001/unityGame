using UnityEngine;
using UnityEngine.UI;

public class MainMenuUI : MonoBehaviour
{
    [Header("Main Menu")]
    [SerializeField] private Canvas mainMenuCanvas;

    [Header("Other Screens")]
    [SerializeField] private Canvas networkManagerUICanvas;
    [SerializeField] private Canvas creditsCanvas;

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

    // PLAY: hide the main menu and show the multiplayer UI.
    public void OpenMultiplayer()
    {
        SetScreens(
            mainMenuVisible: false,
            multiplayerVisible: true,
            creditsVisible: false
        );
    }

    // CREDITS: hide the main menu and show the credits screen.
    public void OpenCredits()
    {
        SetScreens(
            mainMenuVisible: false,
            multiplayerVisible: false,
            creditsVisible: true
        );
    }

    // BACK: return from either secondary screen to the main menu.
    public void BackToMainMenu()
    {
        ShowMainMenu();
    }

    public void ShowMainMenu()
    {
        SetScreens(
            mainMenuVisible: true,
            multiplayerVisible: false,
            creditsVisible: false
        );
    }

    private void SetScreens(
        bool mainMenuVisible,
        bool multiplayerVisible,
        bool creditsVisible)
    {
        SetCanvasVisible(mainMenuCanvas, mainMenuVisible);
        SetCanvasVisible(networkManagerUICanvas, multiplayerVisible);
        SetCanvasVisible(creditsCanvas, creditsVisible);
    }

    private void SetCanvasVisible(Canvas targetCanvas, bool visible)
    {
        if (targetCanvas != null)
        {
            targetCanvas.gameObject.SetActive(visible);
        }
    }

    // EXIT: quit the build, or stop Play Mode when running in the Editor.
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
