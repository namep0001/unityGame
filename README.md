# Unity Multiplayer Party Game

This repository contains the gameplay and networking scripts for the Unity 2–4 player party game.

## Money system

The host-authoritative dollar-bill drop, synchronized collection, local bill animation, particles and wallet HUD are implemented in:

- `MoneyWorldManager.cs`
- `MoneyBillNetworkData.cs`
- `MoneyBillVisual.cs`
- `MoneyVFXPool.cs`
- `MoneyWalletHUD.cs`
- `PlayerNetwork.cs` (replicated wallet and PickUp Animator trigger)

**Setup and testing instructions:** [MoneySystemSetup.md](MoneySystemSetup.md)

The system uses the existing NGO Host session and MusicManager. It does not require a dedicated server or Unity Relay.
