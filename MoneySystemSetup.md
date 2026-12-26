# Money System Setup

The money system is host-authoritative and uses the existing Unity Netcode for GameObjects session. It does not require a dedicated server, Unity Relay, or a Unity Online Service.

## What was added

- `MoneyBillNetworkData.cs`: compact network state for a bill's ID, value, trajectory, seed and scatter state.
- `MoneyWorldManager.cs`: Host spawning, music-stop detection, rarity rolls, pickup validation, bill-state replication and running scatter.
- `MoneyBillVisual.cs`: local procedural fall, flutter, rotation, mesh bending and settling.
- `MoneyVFXPool.cs`: local pooled spawn, landing, scatter and pickup particles.
- `MoneyWalletHUD.cs`: runtime-created local cash display.
- `PlayerNetwork.cs`: Host-write wallet balance, public balance event, running-state query and replicated `PickUp` trigger.

Each bill is a local visual only. There is no NetworkObject, NetworkTransform, Rigidbody or Collider per bill. A single NetworkList replicates bill state; clients reconstruct the same animation from the shared server timestamp and parameters.

## 1. Import the bill art

Create this folder in the Unity project:

```text
Assets/
  Resources/
    Money/
      USD_1_Curved.fbx
      USD_1_Atlas.png
      USD_2_Atlas.png
      USD_5_Atlas.png
      USD_10_Atlas.png
      USD_20_Atlas.png
```

Copy the curved FBX and the five atlas textures from the supplied archive. The flat GLB is not required by this system. All five denominations reuse the curved $1 mesh and apply the matching atlas texture.

Unity imports the FBX and PNGs automatically. The Resources names above are used for automatic fallback loading. You can also assign every asset directly in the MoneyWorldManager Inspector.

The curved FBX's existing mesh topology is retained. The bill visual makes one dynamic mesh copy per pooled visual and updates its vertices at 25 Hz only while the bill is airborne. Its imported front/back UV mapping and texture atlas are preserved. The renderer is configured to render both sides.

## 2. Add the manager to a networked scene object

Recommended setup:

1. Find the scene GameObject that already contains `NetworkObject` and `MusicManager`.
2. Add `MoneyWorldManager` to that same GameObject.
3. Do not add a second NetworkObject to that GameObject.

A separate active scene GameObject named `MoneyWorldManager` is also supported. It must have its own `NetworkObject` (added automatically by the script's RequireComponent attribute), must be present in the networked scene on every peer, and its **Music Manager** Inspector field must reference the scene's MusicManager. Do not create a runtime object with an unspawned NetworkObject and expect its NetworkList to replicate.

The manager owns a NetworkList and must be attached to a network-spawned NetworkObject. It does not need its own registered network prefab when it is an in-scene placed NetworkObject.

The NetworkList is initialized in `Awake`, not in a field initializer. This is required because NGO's NetworkList internally allocates NativeLists and Unity rejects that allocation in a MonoBehaviour constructor.

## 3. Assign the model and textures

On MoneyWorldManager:

- **Curved Bill Model**: assign `USD_1_Curved.fbx`.
- **One Dollar Atlas**: assign `USD_1_Atlas.png`.
- **Two Dollar Atlas**: assign `USD_2_Atlas.png`.
- **Five Dollar Atlas**: assign `USD_5_Atlas.png`.
- **Ten Dollar Atlas**: assign `USD_10_Atlas.png`.
- **Twenty Dollar Atlas**: assign `USD_20_Atlas.png`.
- **Bill Material Template**: optional. If empty, the script tries to use the material imported with the FBX and creates denomination material variants from it.

The FBX is used as the single mesh for every denomination. The selected atlas is changed per denomination.

## 4. Set the spawn area

1. Create an empty GameObject named `MoneySpawnArea`.
2. Put it at the center of the playable floor.
3. Set its Y position to the floor surface.
4. Assign it to **Spawn Area**.
5. Set **Spawn Area Size** to the playable floor dimensions in metres.

The bill landing points are distributed over this local X/Z rectangle. The current implementation assumes a mostly flat floor. Use a separate spawn area for a different floor height.

Initial defaults:
- 40 bills each time the music changes from playing to paused.
- Bills begin about 7 metres above their landing points.
- Falling takes 3.2–5.2 seconds.
- Up to 120 uncollected bills remain active; the oldest are removed when the limit is reached.

## 5. Rarity and value defaults

The Inspector weights are normalized automatically:

| Denomination | Default weight | Rarity |
|---|---:|---|
| $1 | 55 | Common |
| $2 | 30 | Common |
| $5 | 10 | Rare |
| $10 | 4 | Epic |
| $20 | 1 | Legendary |

The weights sum to 100 by default. Change them in the Inspector to rebalance the drops.

## 6. Collection and Animator

Collection is automatic when the local player gets close to a landed bill. No key is required.

The client sends only the bill ID to the Host. The Host checks:
- The sender's own player object.
- The bill still exists.
- The bill has finished falling/scattering.
- The player is within the pickup radius and vertical tolerance.

The Host awards the denomination value, removes the bill from the NetworkList and broadcasts the pickup effect. Simultaneous requests for the same bill cannot award it twice.

The existing `PlayerNetwork` already detects the Animator Trigger named `PickUp`. Confirm that:
- The parameter is still named exactly `PickUp`.
- Its Animator parameter type is **Trigger**.
- A transition from the appropriate locomotion state to your pickup animation uses that trigger.

The Host invokes that existing trigger on all clients. A 0.22-second trigger cooldown avoids repeatedly restarting the animation when a player collects several tightly grouped bills.

The player's wallet is a server-write NetworkVariable inside PlayerNetwork. No separate PlayerWallet NetworkBehaviour needs to be added to the player prefab.

## 7. Cash UI and effects

When MoneyWorldManager spawns, it automatically adds MoneyWalletHUD and MoneyVFXPool to the same local GameObject if they are not already present.

- The HUD appears in the top-left corner and displays the local player's replicated balance.
- The VFX pool creates particle systems locally. They are never networked.
- Effects are played for a money drop, landing, scattering and pickup.
- The HUD reads PlayerNetwork.MoneyBalance; it does not calculate or own the balance.

You can later replace the generated HUD with a custom UI by adding MoneyWalletHUD and assigning its TextMeshProUGUI amount label.

## 8. Running scatter

When a player is sprinting through landed bills, the Host may scatter nearby bills. The probability, radius, count and scatter distance are adjustable in the Inspector. Each bill scatters at most once.

This uses the replicated movement blend-tree value already published by PlayerNetwork. It does not add another movement NetworkVariable.

## 9. Testing

1. Start a Host session.
2. Start the round music.
3. Let the music stop naturally. The Host should spawn the bill batch.
4. Check that the host and all clients see the same bill locations and trajectories.
5. Walk over landed bills. The balance should increase and the `PickUp` animation should play on every peer.
6. Have two players approach the same bill at once. Only one should receive the value.
7. Sprint through landed bills. Some should scatter identically for all players.
8. Test a late joiner while bills are still on the floor. The current bill NetworkList is synchronized to the joining client.

For a quick visual test, enter Play Mode as Host, select the MoneyWorldManager component, open its component context menu and run **Spawn Test Money Drop (Host Only)**. The object must already be network-spawned.

## Notes

- The money assets must be present in every player's build and assigned in the same way.
- The system does not use a dedicated server or Unity Relay.
- The animation is locally reconstructed from Host state; transform positions are not streamed every frame.
- The current flat-floor landing model uses the Spawn Area transform's Y position. Uneven terrain and physics-based bill interactions are intentionally not part of this first implementation.
- A future vacuum ability can use the same host-owned bill IDs and collection validation.
