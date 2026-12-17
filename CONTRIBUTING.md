# Contributing

## Releases (standing rule)

Every new version tag has a GitHub release with the built `dynamic portraits.dfmod` attached. Never ship a version without one.

1. Compile `DynamicPortraitsMain.cs` with `mcs` against DFU's `Managed` DLLs into `prebuilt/DynamicPortraits.dll.bytes` (CI cannot: it needs DFU's DLLs) and commit it.
2. Bump `ModVersion` in `DynamicPortraits.dfmod.json` and commit.
3. `git tag vX.Y.Z; git push origin main vX.Y.Z`. The `Release` workflow checks the tag equals `ModVersion`, packs the .dfmod with `tools/build_dfmod.py` and attaches it (Windows, plus OSX and Linux).

If the workflow fails, fix it and re-run before announcing the version.
