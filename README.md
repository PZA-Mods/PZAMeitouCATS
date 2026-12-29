# PZA's CATS (Combat Assisted Targeting System) for Meitou

Called shots for [MeitouClient](https://github.com/Meitou-Modding-Ecosystem/MeitouClient): pause or slow down time mid-fight, pick an enemy and target specific body parts (head, chest, stomach, arms, legs) with real hit chances, queue your strikes within your Focus budget, and watch them play out.

- **Author:** PZA
- **Licence:** GNU GPLv3 or later ([LICENSE](LICENSE))
- **Mod ID:** `pza.cats`
- **Version:** `0.9.3` (`gameVersion >=0.20.1`, checked up to Meitou `0.57.0`)
- **Steam Workshop (Unlisted Beta):** https://steamcommunity.com/sharedfiles/filedetails/?id=3865832327

## Features

- **Targeting Overlay:** Select one of your fighters near an enemy and press `Shift+N` (rebindable in **Settings > Controls** under **Called shots**), or right-click a nearby hostile and choose **Called Strike**. Click a body-part plaque to select it, click again to queue it, then press **Play**.
- **Pause or Slow-Mo:** **Settings > Mods → Time while picking** defaults to `Pause` (`0.10x` / `0.15x` optional).
- **Aim-to-Call (with PZA's WASD & Controller Support):** Hold Aim (`Right Mouse` / `LT`) to slow time (`0.15x` default) and highlight the body part under your crosshair; step parts with the mouse wheel or D-pad; fire called ranged shots or queue melee strikes.
- **Honest Hit Odds, Focus & Guard:** Displayed percentages reflect the real probability a landed blow strikes the called part (`q + (1 - q) * share`), with a skill-scaling Focus budget and enemy Guard against repeated calls to the same part.
- **Optional Mod Synergy:** Automatically detects **PZA's Director's Kit** + **PZA's SlowMo** (cinematic slow-mo shots), **PZA's WASD & Controller Support** (gamepad picking & aim-to-call), and **Manual Combat** (stands down attack orders for hand-fought fighters).
- **Multiplayer:** Supported on Meitou `0.27.1+` via `PZACats.Meitou.Net.dll` (server-computed odds/Focus and server-wide Lucky strike setting on `0.53+`).

## Building from Source

Requires the .NET 11 SDK and an unpacked MeitouClient release (`MeitouClient.dll`, `Meitou.Simulation.dll`, `Meitou.Core.dll`, `Meitou.Data.dll`, `0Harmony.dll`).

- `Cats/src` builds `PZACats.Meitou.dll` (main code mod, targeting `>=0.20.1`).
- `Cats/net` builds `PZACats.Meitou.Net.dll` (optional multiplayer shim, loaded dynamically on Meitou `>=0.27.1`).
- `tools/ship/make_mod.py` generates the companion empty `PZACats.mod` data file.
