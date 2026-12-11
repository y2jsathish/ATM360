# Migration, refactoring and compliance checklists

## Migration checklist
- [x] M1 `XFS.Platform` project, in both solutions (`ATM360.sln`, `ATM360.XfsExplorer.sln`)
- [x] M2 Explorer uses shared locator, resolver, negotiator
- [ ] M3 registry scan moved to `XFS.Platform`, honours `Xfs:RegistrySearchRoots`
- [ ] M4 `ATM.Devices.Vendors` tokens from profiles (Agent, needs go-ahead)
- [x] M5 (part) Agent: discovery, DLL path, profile event map, top-level event window, WFSOpen negotiation, host monitor probe path, config validation
- [ ] M5 (rest) WFSStartUp negotiation
- [ ] M6 VendorCertification reads Explorer exports
- [ ] M7 XfsSimulator replays profile behaviour
- [ ] M8 translators use capability rules (Agent, needs go-ahead)

## Refactoring checklist
- [x] one DLL search order in the Explorer
- [x] one vendor detection in the Explorer
- [x] Explorer opens services through the shared negotiator
- [ ] E1 Explorer event map from the profile
- [ ] `ATM.Devices.Vendors/VendorProfile.cs` duplicate removed
- [ ] `ctx.Vendor == DieboldNixdorf` in `Translators.cs` replaced (2 places)
- [ ] `ICertificationRule/Provider/Runner` extracted from `Evaluator`

## Compliance checklist (each is a test or a review item)
- [x] No vendor DLL path in code outside `XfsPlatformOptions` defaults (Explorer: checked by `DiscoveryTests`; Agent: open)
- [x] Config is validated at start (`AddXfsPlatform` throws)
- [x] Profile ids, vendor types and tokens are unique (`EveryProfile_HasUniqueIdAndVendorAndTokens`)
- [x] Ambiguous vendor evidence gives Generic with a warning
- [x] Version errors retried, other errors not (`NegotiatorTests`)
- [x] Explorer stays read-only (`ReadOnlyNativeApi`, deny-all execute, source scan test)
- [ ] Agent and Explorer resolve the same DLL on the same fake machine (M5)
- [ ] Source scan: no `VendorType.<vendor>` in monitoring business logic (M8)
- [ ] Each profile with `FieldVerified = true` has a committed export in `vendor-lab/<vendor>/`
