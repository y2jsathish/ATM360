# Profile governance (Rules 2, 5 and 6)

## Architecture and inheritance

```
IXfsVendorProfile
  XfsVendorProfileBase        documented XFS behaviour: Documented event map, [2.00-3.50, swapped, wide] open attempts
    GenericXfsProfile         base only, VendorType.GenericXfs
    DieboldNixdorfProfile     field verified: event map +20..+23, swapped words first for WFSOpen, no idle card events, SIU aux is not tamper
    NcrProfile                tokens only, FieldVerified = false
    HyosungProfile            tokens only, FieldVerified = false
    GrgProfile                tokens only, FieldVerified = false
    OkiProfile                tokens only, FieldVerified = false
```

Override model: a profile overrides a property only when the vendor differs from the documented behaviour and there is evidence. The evidence goes in the XML comment of the override and in `Compatibility.Evidence`. An override without evidence is rejected in review. `FieldVerified` stays false until a certification run on real hardware is committed under `vendor-lab/<vendor>/`.

## Rule 2: where vendor logic lives

| Logic | Location | Today |
|---|---|---|
| Event message numbers | profile `EventMessages` | profile exists; Agent still uses default in `XfsOptions` |
| Version words order | profile `OpenVersionAttempts`, `StartUpVersionAttempts` | in use by the Explorer |
| Capability rules | profile `Capabilities` | defined; translators do not read them yet (M8) |
| Status mapping and state translation | `ATM.Devices.Xfs` translators keyed by `profile.Vendor` | two DN branches in `Translators.cs`, one DN override in `StatusMapping.cs` |
| Detection tokens | profile `DetectionTokens` | duplicate list in `ATM.Devices.Vendors/VendorProfile.cs` (M4) |

Not allowed: JSON for any row above.

## Rule 5: profile-based execution

Environment Discovery, Vendor Detection, Profile Resolution, Translator Selection, Canonical Model.

- Factory: `XfsVendorProfiles.All`, `ById`, `ByVendor`, `ByDisplayName`.
- Resolver: `IXfsVendorProfileResolver` (override, single match, else Generic; ambiguity warns).
- Strategy: `IXfsVersionNegotiator` takes the profile's attempt list.
- DI: `services.AddXfsPlatform(options)` registers profiles, resolver, negotiator and discovery.

Prohibition: no `if (Vendor == DN)` in Agent business logic. Current violations (all inside the translation layer, none in the monitoring business logic): `Translators.cs` lines 63 and 499. Both become profile capabilities in M8. The compliance check is a source scan test (same technique as the Explorer's forbidden-string test): fail when `VendorType.` appears in `src/Monitoring`, `src/Host`, or `src/Api` outside an allow-list. Not yet written: it would fail today in `ATM.Devices.Vendors/Adapters.cs`, which is the adapter registry and is allowed.

## Rule 6: adding a vendor

Example: Fujitsu.

1. Add `Fujitsu` to `VendorType` (`ATM.Devices.Abstractions/Enums.cs`) and its display name in `VendorCertification/Model.cs` (`Vendors.Folder`, `Display`). One line each.
2. Add `FujitsuProfile : XfsVendorProfileBase` with `Id = "Fujitsu"`, tokens `["fujitsu", "glory"]` only if verified, `FieldVerified = false`.
3. Add it to `XfsVendorProfiles.All`.
4. Run the Explorer on a Fujitsu machine, commit the export under `vendor-lab/Fujitsu/`. Override the profile only where the export proves a difference (event map, version words, capability).
5. If a status word differs, add a translator override keyed by the profile (never in the monitoring code).

Impact analysis: no change to Agent monitoring logic, Fleet Management or Remote Operations. Files touched: 3 to 5, estimated 1 day for the profile plus the lab run. Tests: `EveryProfile_HasUniqueIdAndVendorAndTokens` fails if the vendor id, vendor type or tokens collide.

Note: `VendorType` is referenced by Fleet and Remote Operations enums and maps (`Fleet/Compliance/Vendor.cs`, `RemoteOperations/Model.cs`, `Fleet/AssetManagement/Model.cs`). Those are out of scope and untouched; adding a vendor will need a matching entry there, which is a separate change.
