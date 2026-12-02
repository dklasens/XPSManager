# Security design

XPS Manager crosses several privilege boundaries: an elevated UI, a LocalSystem service, firmware writes, and a self-updater. This page lists each one and its protection. To report a vulnerability, see the [security policy](../SECURITY.md).

| Boundary | Protection |
| --- | --- |
| **Firmware writes (BIOS WMI)** | Only `PrimaryBattChargeCfg`, `CustomChargeStart`, `CustomChargeStop` and `ThermalManagement` can be written. Values are validated against what the BIOS advertises, written, then read back. A BIOS administrator password makes everything read-only. |
| **Fan control (Dell SMM via WMI)** | A fixed opcode allowlist with RPM bounded to 3,000–6,800. Any failed write rolls back to BIOS control. Writes are limited to validated models unless an administrator opts in. No kernel driver is installed or loaded. |
| **Fan safety** | The BIOS takes back control at 90 °C, after three missing readings, when the service stops or the system shuts down, after a failed write, and when the app crashes while hosting the loop. The EC also resets to automatic control on sleep. CPU thermal throttling is independent of XPS Manager. |
| **Cross-process coordination** | `Global\XpsManager.BiosOperation.v1`, a mutex with an Administrators/SYSTEM-only ACL. |
| **Service** | LocalSystem, installed by the MSI from Program Files only. The installer applies an ACL so only Administrators and SYSTEM can write the install folder. Service DACL: Administrators/SYSTEM have full control; interactive users can query status only. The service accepts two custom controls (128 re-reads the configuration, 129 re-asserts fan control) and no other input. There is no named pipe or network listener. |
| **Configuration** | `HKLM\SOFTWARE\XpsManager\Policy`: Administrators/SYSTEM can write, Users can read. It is parsed as JSON and normalised (bounds, curve validity, unknown references become BIOS auto) before use. |
| **Elevated UI** | `requireAdministrator` manifest. Native calls resolve from System32 only (`DefaultDllImportSearchPaths`). URLs open through `explorer.exe`, so browsers never run elevated. |
| **Start with Windows** | A per-user Task Scheduler task running at Highest. It is offered only when the app runs from the MSI's protected Program Files folder: an auto-elevating task pointing at a user-writable EXE would let any process running as that user gain administrator rights. The MSI deletes the task on uninstall. |
| **Machine data** | `%ProgramData%\XpsManager` (logs, update downloads, the task XML) is created with an Administrators/SYSTEM-only write ACL. The MSI creates the folder and its `Logs` and `Updates` subfolders, or takes them over, with that ACL and Administrators as owner. A portable copy refuses any existing folder that has another owner or is a reparse point. |
| **Updates** | HTTPS to `api.github.com` and `github.com` only, with release assets selected by exact name. Downloads go to the protected folder and must match `SHA256SUMS.txt` from the same release. When the running build is Authenticode-signed, the update must be signed with the same subject and public key. The install command line rejects shell metacharacters in paths. |
| **Diagnostics** | The report excludes the battery serial and PPID. |

## Known limitations

- **Release builds are not code-signed yet.** Until they are, the checksum protects against corrupted or substituted downloads, but not against a compromised GitHub account or release. Signing (planned through SignPath for OSS or Azure Trusted Signing) turns on the updater's signer pinning automatically.
- The policy trusts Windows' power-mode notifications. Any administrator can change the Windows power mode, and therefore the applied Dell profile. That matches Windows' own trust model.
- Fan limits are model-specific. The opt-in for unverified models is deliberate, and the UI warns about it.

The version 2 service and installer had a different design; their checks are kept in [V2-VALIDATION.md](V2-VALIDATION.md).
