# Configuration governance (Rule 1 and Rule 4)

## Principle

Configuration says where things are on this machine. It never says how a vendor behaves. Anything that changes a status mapping, an event mapping, a state translation, a version rule or a capability is code in `XFS.Platform/Profiles` (see 03-PROFILE-GOVERNANCE.md), reviewed, versioned and covered by tests.

## What may be configured (Rule 1)

Section `Xfs` bound to `XfsPlatformOptions` (`src/Xfs/XFS.Platform/Configuration`).

| Setting | Default | Meaning |
|---|---|---|
| `DiscoveryMode` | `Auto` | `Auto` searches in the fixed order below. `Configured` uses only `DllPath` and nothing else. |
| `DllPath` | empty | Explicit XFS manager DLL. First in the search. |
| `AdditionalDllPaths` | `["C:\\ProBase\\bin\\msxfs.dll"]` | Extra locations after the system folders, in order. The DN default is here, not in code. |
| `RegistrySearchRoots` | `HKLM\SOFTWARE\XFS`, `HKLM\SOFTWARE\WOW6432Node\XFS`, `HKU\.DEFAULT\XFS` | Where SERVICE_PROVIDERS and LOGICAL_SERVICES are read. HKU\.DEFAULT is where the DN200V keeps its 13 logical services. |
| `CustomVendorPaths` | empty | `{ "NCR": ["C:\\Program Files\\NCR\\APTRA"] }`. Folder or DLL. Keys must be known profile ids. |
| `VendorOverride` | empty | Profile id (DN, NCR, Hyosung, GRG, OKI, Generic). Skips detection. For a machine where the evidence is wrong. |
| `EvidencePath` | `vendor-lab` | Where certification evidence is written. |
| `TraceStoragePath` | `traces` | Where traces are stored. |
| `DiscoveryCacheSeconds` | 300 | Reuse time of a discovery result. |

Search order (all consumers): `DllPath`, `ATM360_XFS_DLL`, `SysWOW64`, `System32`, `CustomVendorPaths`, `AdditionalDllPaths`, PATH.

Logical service discovery roots are `RegistrySearchRoots`; vendor detection rules are the profile detection tokens plus `VendorOverride` and `CustomVendorPaths`. Detection tokens are code, because a wrong token changes which translators run.

Example:

```json
{
  "Xfs": {
    "DiscoveryMode": "Auto",
    "DllPath": "",
    "AdditionalDllPaths": [ "C:\\ProBase\\bin\\msxfs.dll", "D:\\Vendor\\bin\\msxfs.dll" ],
    "RegistrySearchRoots": [ "HKLM\\SOFTWARE\\XFS", "HKLM\\SOFTWARE\\WOW6432Node\\XFS", "HKU\\.DEFAULT\\XFS" ],
    "CustomVendorPaths": { "NCR": [ "C:\\Program Files\\NCR\\APTRA" ] },
    "VendorOverride": "",
    "EvidencePath": "vendor-lab",
    "TraceStoragePath": "traces"
  }
}
```

## What must not be configured (Rule 2)

Status mappings, event mappings, event message numbers (+20..+23 for DN), state translations, version compatibility and word order, capability rules, translator selection. Reason: the DN200V showed each of these is a field finding with evidence. A JSON switch for them lets one site silently diverge and makes a certification result meaningless.

## Validation rules

`XfsPlatformOptionsValidator.Validate` returns every problem; `AddXfsPlatform` throws at start-up on any.

1. `Configured` mode needs `DllPath`.
2. `DiscoveryCacheSeconds` is not negative.
3. No empty entry in `AdditionalDllPaths` or a vendor's path list.
4. Every `RegistrySearchRoots` entry starts with `HKLM\`, `HKU\` or `HKCU\`.
5. `CustomVendorPaths` keys are known profile ids.
6. `VendorOverride` is a known profile id.

## Default configuration and migration

Defaults are the class initialisers, so a machine with no `Xfs` section behaves like the DN200V-tested Explorer. Migration of existing settings:

| Existing | Becomes | When |
|---|---|---|
| Agent `Xfs:LibraryPath` (appsettings.json line 47, `XfsLibraryResolver.LibraryPath`) | `Xfs:DllPath` (read old key as fallback for one release) | M5 |
| Agent HostMonitor `XfsManagerPath` (`Options.cs:70`) | `Xfs:DllPath` | M5 |
| Explorer env var `ATM360_XFS_DLL` | unchanged, step 2 of the search | done |
| Explorer Settings tab DLL override (`EnvironmentDiscoveryOptions.XfsDllOverride`) | feeds `Xfs:DllPath`; this also fixes the earlier finding that the override did not take effect in discovery | done |
| Explorer `EnvironmentDiscoveryOptions.XfsDllCandidates` | removed; replaced by the shared order | done |

## Rule 4: one discovery for Explorer and Agent

The Explorer calls `XfsEnvironmentDiscovery` today (`EnvironmentDiscovery.Capture`, `XfsManagerLocator.Find`). The Agent must register `AddXfsPlatform(options)` and resolve `IXfsEnvironmentDiscovery` at start-up (step M5). Until then the Agent and the Explorer can find different DLLs on the same machine. Compliance test to add in M5: both resolve the same path on a fake machine with `C:\ProBase\bin\msxfs.dll`.
