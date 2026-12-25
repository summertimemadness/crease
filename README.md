# Crease for Cricket 26 • Linux x86-64 preview

An independent, GPL-3.0-or-later, local mod manager. Tested on Debian x86-64 with simulated game data. A physical Deck and an actual game installation are still untested. Use a clean Steam copy. No game assets, community mods, Windows launcher, or account credentials are bundled.
See [Deck components](deck/README.md) for the separate Linux sidecar, Lua tools, Steam detection and broadcast download helpers. The public build does not install camera or HUD packs.

## Steam Deck quick start

1. Switch to Desktop Mode. Extract the entire archive into your home directory. In Dolphin, right-click **Crease**, select **Properties → Permissions** and enable **Is executable** if needed. Open it with a double-click. Keep it on a Linux filesystem that permits execution.
2. Close Cricket 26 and pause updates. Select the folder containing `data/data-0.blobset.pc` if prompted. Detection reads Steam libraryfolders.vdf and appmanifest_3468650.acf, including custom libraries, Flatpak Steam and /run/media mounts.
3. Choose **GameBanana**. Select a trusted texture listing, then a ZIP or .c26pack. For a tested package format, look for [Mumbai Indians IPL 2027 Jersey](https://gamebanana.com/mods/761654). **Import** also accepts a compatible archive you downloaded yourself.
4. Tap the installed pack, choose **Enable** and confirm. Initial indexing reads many game files. Leave Crease open until it finishes. Start the game normally through Steam for offline use. Crease can be closed. This does not change how Steam launches Cricket 26.
5. **Disable** restores that pack’s slots. **Uninstall** also removes the imported copy. **Restore all** returns all managed slots to their pre-mod bytes and keeps imported packs disabled. Do this before updates, moving the game, verifying in Steam or using another manager.

The GUI uses the system GTK 3 library. The CLI works without GTK. The self-contained .NET 10 executable needs a standard glibc Linux desktop with libstdc++, libgcc, zlib, OpenSSL and CA certificates for downloads. It may cache runtime components in ~/.net. No root, system partition edits, Proton or .NET installation needed for the manager. If double-click fails, run from Konsole for diagnostics.

## Direct use from Konsole

Open the extracted folder in Konsole. These commands fetch the tested example and check the installed game before enabling it. Each command can also take `--game "/path/to/Cricket 26"` before the command name.

```sh
chmod +x Crease
./Crease detect
./Crease get 761654 1949116
./Crease check mumbai_indians_ipl_2027_jersey
./Crease enable mumbai_indians_ipl_2027_jersey
./Crease list
# When finished, with the game closed
./Crease restore
```

Use `browse 1`, `browse 2` and so on for pages, then `files MOD_ID` and `get MOD_ID FILE_ID`. IDs, availability and content may change. Use `inspect ARCHIVE` for offline package validation, `install ARCHIVE` to store a disabled copy or `apply ARCHIVE` to install and enable. A failed enable leaves the pack installed. Use `disable PACK_ID` or `uninstall PACK_ID` as needed. Check builds the replacement assets in temporary storage and asks the engine to preflight the operation. It can create an index and recover previous transactions.

## Compatibility and recovery

- Public [GameBanana category 49896](https://gamebanana.com/mods/cats/49896) includes many incompatible listings. Crease uses the public GameBanana API, not Extra Cover's account service. Downloads require a current ZIP or .c26pack marked clean by GameBanana and matching its reported length and MD5. Those checks cannot guarantee safety. Only use trusted authors. Listings are checked at import and game targets at enable time.
- One ZIP-format pack, one manifest.json, a simple id and files with src/dest. Supports Pack Studio DDS mini-TXPK textures and includes engine paths for KPXT textures and Wwise WEM/BNK audio. Only mini-TXPK has been exercised with a real community download. The WEM lifecycle test uses dummy RIFF data. Other formats remain unverified. Older audio without fingerprints depends on matching game indexes. No automatic conflict merging. No scripts, feature.dat, gameplay, HUD designs, cameras, arbitrary files, injectors, signature overrides, DRM or anti-cheat changes. No online safety guarantee.
- Keep the hidden **.crease** directory inside the game root intact. It holds packs, the game index, ledger, original files while enabled and any recovery journal. Allow space for unpacked packs, temporary repacks and copies of changed files. Originals are pre-change bytes, so start from a verified installation. Do not use other managers simultaneously. Game process detection is best effort.
- After interruption reopen the same game at the same mount path before playing. Pending engine operations are rolled back or adopted. If game or backup hashes have changed, Crease refuses to overwrite them. Preserve .crease and your saves. If normal restoration is impossible, use Steam **Properties → Installed Files → Verify integrity** with the game closed. Only after a successful clean verification, move the old .crease folder outside the game for safekeeping and start fresh. Never copy old backups over a new game build. Verification can require large downloads.

## Source and verification

[Release v0.7.0](https://github.com/officialasit/extracover-releases/releases/tag/v0.7.0) supplied the engine source, SHA-256 `333ac80d354dd3c8f75fd9e0c700441c55517835acdaab484d11968ad1199e8b`. The matching Windows NSIS installer was inspected without executing it. No .c26pack files were listed in the app archive. The [official guide](https://officialasit.github.io/extracover-pub/guides/install-cricket-26-mods/) describes separate community downloads. The [SDK](https://github.com/officialasit/extracover-sdk) documents a separate feature format.

Original source and author notices are in upstream. Modified code is in src. Changes include portable net10.0 targets, Linux texture path handling and disk checks, switch guards, a new entry point, Steam detection, ZIP validation, catalog access, ledger handling and GTK interface. The proprietary desktop application and Pack Studio are excluded. See upstream/LICENSE, upstream/NOTICE, upstream/LICENSING.md and notices. The upstream Windows README only describes the original engine.

With .NET SDK 10 (tested 10.0.405, runtime 10.0.16) and NuGet access, run `./build.sh`. The sole explicit external package is ZstdSharp.Port 0.8.1. Run `python3 tests.py dist/Crease`. For fault injection run `dotnet build src/Cli` then `python3 tests.py src/Cli/bin/Debug/net10.0/Crease.dll`. Append a local path to the example jersey ZIP to test all eight textures on generated stock slots and compare restored bytes. No game installation is used by the test fixture.
