using Unity.Netcode;
using UnityEngine;
using UnityEngine.UI;

[DisallowMultipleComponent]
[RequireComponent(typeof(Slider))]
public class PlayerSensitivitySlider : MonoBehaviour
{
    [SerializeField] private Slider sensitivitySlider;
    [SerializeField, Min(0.01f)] private float minimumSensitivity = 0.1f;
    [SerializeField, Min(0.02f)] private float maximumSensitivity = 5f;
    [SerializeField, Min(0.01f)] private float defaultSensitivity = 1f;
    [SerializeField] private string playerPrefsKey = "Player_MouseSensitivity";

    private PlayerNetwork localPlayer;

    private void Awake()
    {
        if (sensitivitySlider == null)
            sensitivitySlider = GetComponent<Slider>();

        maximumSensitivity = Mathf.Max(maximumSensitivity, minimumSensitivity + 0.01f);

        sensitivitySlider.minValue = minimumSensitivity;
        sensitivitySlider.maxValue = maximumSensitivity;

        float initialValue = PlayerPrefs.GetFloat(
            playerPrefsKey,
            defaultSensitivity
        );

        sensitivitySlider.SetValueWithoutNotify(
            Mathf.Clamp(initialValue, minimumSensitivity, maximumSensitivity)
        );
    }

    private void OnEnable()
    {
        sensitivitySlider.onValueChanged.AddListener(OnSliderValueChanged);

        PlayerNetwork.LocalPlayerSpawned += BindToPlayer;
        PlayerNetwork.LocalPlayerDespawned += UnbindFromPlayer;

        TryBindToCurrentLocalPlayer();
    }

    private void OnDisable()
    {
        sensitivitySlider.onValueChanged.RemoveListener(OnSliderValueChanged);

        PlayerNetwork.LocalPlayerSpawned -= BindToPlayer;
        PlayerNetwork.LocalPlayerDespawned -= UnbindFromPlayer;

        localPlayer = null;
    }

    private void TryBindToCurrentLocalPlayer()
    {
        if (NetworkManager.Singleton == null ||
            !NetworkManager.Singleton.IsListening)
        {
            return;
        }

        NetworkObject localPlayerObject =
            NetworkManager.Singleton.SpawnManager.GetLocalPlayerObject();

        if (localPlayerObject == null)
            return;

        BindToPlayer(localPlayerObject.GetComponent<PlayerNetwork>());
    }

    private void BindToPlayer(PlayerNetwork player)
    {
        if (player == null || !player.IsOwner)
            return;

        localPlayer = player;
        localPlayer.SetMouseSensitivity(sensitivitySlider.value);
    }

    private void UnbindFromPlayer(PlayerNetwork player)
    {
        if (localPlayer == player)
            localPlayer = null;
    }

    private void OnSliderValueChanged(float value)
    {
        PlayerPrefs.SetFloat(playerPrefsKey, value);

        if (localPlayer != null)
            localPlayer.SetMouseSensitivity(value);
    }
}