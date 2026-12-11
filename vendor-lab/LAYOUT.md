# vendor-lab layout and workflow

One folder per vendor (`DN`, `NCR`, `Hyosung`, `GRG`, `OKI`). Created by `ATM360.VendorCertification init --root vendor-lab` (never overwrites `results.json` or `pilot.json`).

| Folder | Content | Source |
|---|---|---|
| `Environment/` | environment snapshot JSON/MD (OS, DLL path and version, vendor, warnings) | Explorer export |
| `Registry/` | XFS registry views (providers, logical services) | Explorer export |
| `StatusCaptures/` | raw status payloads, decoded values, trace | Explorer export |
| `EventCaptures/` | raw event bytes, decoded events, `STATUS_CHANGE` rows from Watch | Explorer export |
| `Mappings/` | observed raw-to-canonical tables, differences from the DN table | analyst, from the captures |
| `Certification/` | checklist and rule results | Explorer / `VendorCertification` |
| `evidence/` | attachments referenced by `results.json` (hashed with SHA-256) | analyst |
| `Firmware/` | firmware, XFS manager and provider versions | analyst |
| `Screenshots/` | photos and screenshots | analyst |
| `ValidationReports/` | signed-off reports | analyst |

Lifecycle of evidence: captured on a machine, exported by the Explorer, copied into the folder, referenced from `results.json` with its hash, checked by `ATM360.VendorCertification validate`, reviewed, then frozen in a commit. Never edit a captured file; add a new capture. Never commit secrets, card data or account numbers; the Explorer is read-only and records only device status, but check exports for machine names you do not want in the repository.

Import: copy the Explorer export into the folders above, then `add-evidence` to hash a file into `results.json`. Check: `validate`. Export: `report`.
