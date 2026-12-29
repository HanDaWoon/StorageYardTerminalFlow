# Storage Yard & Terminal Flow

[한국어](README.ko.md) · [Paradox Mods](https://mods.paradoxplaza.com/mods/175034/Windows)

This Cities: Skylines II mod lets several trucks load or unload in the same simulation step when they reach separate, clear positions in one facility. Trucks keep their assigned destinations. The game handles the cargo transfer, inventory and return trip.

The mod recognizes the small, medium and large **Storage Yard**, the **Cargo Train Terminal** and the **Cargo Transfer Station**. It works inside these five stock facilities. It leaves public roads, junctions and train scheduling alone.

## Getting started

Enable one copy of the mod in your Paradox Mods playset and restart the game. Remove any manually installed duplicate before starting. Open **Options → Storage Yard & Terminal Flow**. The first two options are enabled by default.

| Option | Default | What it does |
| --- | --- | --- |
| Smooth truck arrivals | On | Recognizes a slow truck on its final approach to its assigned loading point. |
| Serve multiple trucks in the loading area | On | Requires smooth arrivals. Checks each truck and trailer for clearance before grouping deliveries. Turn this off to use the basic arrival rules. |
| Ignore truck collisions inside facilities | Off | Allows a truck to pass a moving truck on eligible internal lanes. Both options above must be on. Vehicles may visibly overlap while driving. |
| Record throughput and queues | Off | Writes local CSV files under `ModsData/StorageYardTerminalFlow`. You can also record with optimization off. Disable this option after a comparison to stop adding data. |

The settings follow the game's English or Korean language selection. In 1.6.1, switching off **Smooth truck arrivals** also disables the multi-truck control. Turning smooth arrivals back on restores your previous choice.

## How trucks move through queues

In a storage yard or cargo train terminal, a truck close to its bay can finish its delivery during the final braking step. On the final straight, the limit is 4.2 m/s within 2.5 m of the bay. In the train terminal it rises to 5.5 m/s within 1.6 m. These are speed checks. The mod never accelerates a truck to meet them. A lone slow truck on the terminal's final lane can also qualify within 9.6 m if its path and clearance checks pass. The transfer station keeps its separate approach rules.

With collision ignoring enabled, the vehicle blocking a pass must be moving at least 0.5 m/s. This keeps trucks from trying to pass through a stopped queue. Loading clearance and the game's gate merging rules still apply. Leave this option off if you prefer trucks to yield to one another.

Two trucks still need room for their cabs and trailers to unload together. A narrow aisle, a busy exit or a queue on the road outside can limit throughput. Results vary by facility and traffic.

## Building from source

Use PowerShell 7 with the Roslyn assemblies bundled in `$PSHOME`. The build reads the managed assemblies from your installed game. This release targets game version **1.7.0f1**.

```powershell
pwsh -NoProfile -File ./build.ps1
pwsh -NoProfile -File ./verify.ps1
```

Both scripts default to the Steam installation folder. If you installed the game elsewhere, pass `-GamePath` to both scripts. Verification checks the compiled simulation code and runs the geometry and scheduling tests without launching the game.

The installable file is `dist/StorageYardTerminalFlow/StorageYardTerminalFlow.dll`.
