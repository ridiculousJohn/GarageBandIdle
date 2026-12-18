# Unity 6.7 upgrade follow-up

The upgrade from 6000.6.10f1 to 6000.7.1f1 is in `cf898ef`. The Editor recompiled all three assemblies without the 63 original C# warnings. All four Addressables migration flags are now set. The earlier import worker exception did not leave a pending migration.

## Verify the player builds

- [ ] Build the Windows and Android Development and Production profiles in `Assets/Settings/Build Profiles`. Check Android first. The isolated Editor used to generate profiles crashed during Android setup, so the Android assets were assembled from Unity's serialized platform settings and checked against the project settings.
- [ ] Confirm that Development uses Checked and Production inherits Release. Development builds must run content and widget validation at boot. Release builds must omit both calls while retaining runtime content fault checks. See the [boot requirements](garage-band-idle-design.md#L2736). Compiled C# inspection confirmed the calls under Editor and Checked symbols and their absence under Release symbols. Full player builds remain unverified.
- [ ] Enter Play mode twice with domain reload disabled. Confirm the second boot loads content and creates widgets, with no stale singleton state.

## Review rendering warnings

- [ ] **TextMeshPro HDRP shaders.** Check player dependencies and dynamic shader lookups for `TMP_SDF-HDRP LIT` and `TMP_SDF-HDRP UNLIT` under `Assets/TextMesh Pro/Shaders`. All quality levels use URP's 2D Renderer and no direct project references were found. If both graphs are unused, obtain John's approval before removing the graphs and their metadata.
- [ ] **URP terrain shaders.** Check whether any shipped content needs terrain. If unused, evaluate disabling **Include Terrain Shaders** in [URP Graphics Settings](https://docs.unity.com/en-us/engine/6000.7/manual/render-pipelines/universal-render-pipeline/urp-reference/urp-global-settings). Check player inclusion and Editor import warnings separately. The build setting may leave the import warnings for Terrain/Lit and its hidden base pass unchanged.
- [ ] **UI Toolkit theme priority.** Check hover, focus and selected states in the Rendering Debugger. The [6.7 theme migration](https://docs.unity.com/en-us/engine/6000.7/manual/upgrade-guides/upgrade-guide-unity67) scan flagged 34 selectors, all in Render Pipeline Core's `RuntimeDebugWindow.tss`. No game theme selectors were flagged. Keep the new priority behavior and record any visible regressions.

## Investigate Unity installation and package diagnostics

- [ ] **Built-in package fingerprints.** The upgrade machine's `Logs/upm.log` reports 40 missing `.sha1` files for built-in modules. Compare the Editor's `Data/Resources/PackageManager/BuiltInPackages` directory with a known-good Windows installation of 6000.7.1f1. Establish whether the installation or Unity distribution is responsible before choosing a repair or patch.
- [ ] **Render Pipeline Core.** Check whether the partial-class diagnostic for `Packages/com.unity.render-pipelines.core/Editor/Deprecated.cs` recurs on a fresh import with URP 17.7.0. If reproducible, check Unity's issue tracker and release notes for a supported fix. Report it upstream if unresolved.
