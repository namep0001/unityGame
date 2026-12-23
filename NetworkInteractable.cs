using System;
using Unity.Netcode;
using UnityEngine;

[DisallowMultipleComponent]
[RequireComponent(typeof(NetworkObject))]
public class NetworkInteractable : NetworkBehaviour
{
    [SerializeField] private string interactionPrompt = "E - Interact";

    // Subscribe from a server-side component, or override InteractServer in a derived class.
    public event Action<PlayerNetwork> ServerInteracted;

    public string InteractionPrompt => interactionPrompt;

    public virtual bool CanInteract(PlayerNetwork player)
    {
        return player != null && IsServer;
    }

    public virtual void InteractServer(PlayerNetwork player)
    {
        if (!IsServer || player == null)
            return;

        ServerInteracted?.Invoke(player);

        Debug.Log(
            $"{player.PlayerDisplayName} interacted with {name}. " +
            "Add a derived interactable component to implement its reward or purchase."
        );
    }
}
