# CPU DTS and fan validation plan

Target: XPS 14 DA14260, Core Ultra X7 358H. Requested readings: **CPU Package under HWiNFO's DTS group**, plus both fans independently. Enhanced CPU Package, an anonymous firmware temperature and the maximum Intel DTT participant temperature are not interchangeable with DTS.

## Scope and references

Use the already-installed Dell diagnostic WMI and Intel thermal-framework interfaces. HWiNFO is a comparison instrument for this investigation, not an application dependency. No new kernel driver, fan-control operation or BIOS write is required by the test harness. The production app is unchanged while evidence is collected.

Earlier bounded probes found two Dell fan-speed responses (2818 and 2879), a firmware temperature response of 46, and changing Intel DTT temperature values. Dell's type/name getters returned unsupported. Those observations establish access, but do not establish CPU DTS identity or fan scaling.

Reference contracts:

- [Dell SMM/WMI getter descriptions and limitations](https://docs.kernel.org/hwmon/dell-smm-hwmon.html).
- [HWiNFO author's discussion of DTS versus Enhanced on this CPU](https://www.hwinfo.com/forum/threads/issues-for-panther-lake.11084/).
- HWiNFO shared-memory v2 layout, exported sensor names/IDs and polling timestamps. Read under its published mutex, validate bounds and reject stale data.

## Tests, in order

1. **Inventory:** capture HWiNFO's actual group/reading names and IDs. Select DTS / CPU Package explicitly and find both fan entries. Check that the reference updates and is not expired. Record the polling period.
2. **Discovery:** check Dell's diagnostic signature, read fan indices 0 and 1 and temperature indices 0–9 once. Use only the documented signature/temperature/fan-speed getter commands. Retain unsupported responses as unavailable; do not convert them to zero.
3. **Paired capture:** bracket each direct read with HWiNFO snapshots. Record timestamps, reference poll times, raw responses and per-interface duration. Sample after each new reference publication (two seconds on this machine), detecting updates with 50 ms shared-memory checks. Compare only finite values with an adequately fresh reference.
4. **Variation:** record idle, a brief bounded CPU workload, and cooling. Keep the BIOS/Windows power mode unchanged. Use one worker for light load and at most two workers for moderate load; stop load if DTS reaches 90°C or the reference becomes unavailable. Agreement at one nearly constant temperature is insufficient evidence.
5. **Analysis:** compare every candidate temperature independently with the specified DTS reference and with Enhanced. Report bias, median/p95/max absolute error, correlation, range and timing sensitivity. Compare both fan mappings, with direct RPM and any documented scale. Do not fit an arbitrary multiplier to manufacture agreement.
6. **Overhead:** report median/p95/max query duration and sampler process CPU cost. Firmware/SMM overhead can extend outside process CPU counters, so these are not complete energy measurements. Prefer slow foreground-only polling; check for visible latency before integrating.
7. **Resilience:** exercise invalid/truncated shared-memory data in pure tests; verify missing HWiNFO/permissions/unsupported sensors fail without fabricated readings. Candidate integration will need separate minimise/resume, sleep/wake, fan-stop and provider-restart checks.

## Provisional acceptance criteria

- CPU: identify the DTS source, not just a correlated temperature. At steady state, target median absolute difference <=2°C and p95 <=5°C with recorded polling skew. A large consistent offset, long response delay or better agreement with Enhanced rejects the candidate as DTS.
- Fans: each fan must correspond to its own reference. Target >=95% of paired samples within max(100 RPM, 5% of the reference), accounting for timing. Confirm both nonzero speed and eventual fan-stop behaviour.
- Capture at least 60 paired samples with meaningful temperature/speed variation; otherwise report the accuracy result as limited or inconclusive.
- No safety-control writes, unbounded native reads, hidden polling in the background service, or new driver installation as part of these tests.

## Implementation decision

Integrate only readings that satisfy identity and accuracy checks. If Dell/Intel interfaces expose an Enhanced or other temperature but not DTS, report that limitation. A driver-backed MSR implementation would be a separate design/security decision. Do not silently substitute another temperature under a CPU DTS label.

Machine-specific raw captures belong in ignored `artifacts/sensor-validation/`. Record the measured findings here after analysis, keeping identifiers out of published documentation.

## Reproduce

Open HWiNFO's live Sensors Status window and enable Shared Memory Support. The free edition's time limit must not have expired. Then:

```powershell
dotnet run --project tools/SensorChecks -c Release -- --self-test
# Read reference inventory only (no platform queries or workload):
./tools/SensorChecks/bin/Release/net10.0-windows/SensorChecks.exe --inventory artifacts/hwinfo-inventory.json
# Elevated paired capture; no workload by default:
./tools/Run-SensorComparison.ps1 -Seconds 180 -Mode idle
# Optional, bounded workload with baseline and recovery:
./tools/Run-SensorComparison.ps1 -Seconds 180 -Mode exercise
```

The launcher records the selected run directory in `artifacts/sensor-validation/latest-run.txt`. Each successful run contains reference inventory, paired JSONL data, query/CPU timings, full comparison statistics and a readable analysis log. Compare raw current values; neither minimum/maximum summaries nor fitted offsets are used to claim accuracy.

The tool fails before platform polling/load if the required DTS / CPU Package reference is absent. Shared-memory parsing has checks for truncation, invalid signatures, bad bounds/indices and stale data. A pure analysis check verifies that perfect correlation with a 10°C offset does not count as agreement.

## Reference connection verified (12 November 2026)

HWiNFO 8.54-6090 initially showed Shared Memory Support checked and saved `SensorsSM=1`, but did not create its shared-memory object. This was confirmed both as administrator and by enumerating the Windows object directories. Closing HWiNFO normally and reopening it in Sensors-only mode made the feed available. An ordinary, non-administrator reader can then access it; administrator rights remain necessary for the direct Dell/Intel WMI queries on this machine.

The live format is version 2, revision 1, with signature bytes `HWiS`, 392-byte sensor elements and 460-byte reading elements. The mapping reserves 22,532,096 bytes, substantially more than its populated sections. The reader now validates and copies only those populated sections, with a 16 MiB payload limit, checked bounds, non-overlapping sections and the vendor mutex. Fixture checks cover both element layouts and a small payload within a larger reserved mapping. The original English name/value fields remain at the documented prefix offsets.

Verified reference identities:

| Reading | Sensor ID | Instance | Reading ID |
| --- | --- | --- | --- |
| DTS / CPU Package | `0xf0000400` | 0 | `0x010001fe` |
| DTS / Core Max | `0xf0000400` | 0 | `0x010001ff` |
| Enhanced / CPU Package | `0xf0002a00` | 0 | `0x01000004` |

At discovery, HWiNFO exported 384 readings, including 45 temperatures and **zero fan/RPM entries**. A second inventory checked every reading type, label and unit, so this absence is not just the temperature/fan parser filter. A HWiNFO comparison of the two fan channels cannot be claimed until fan references are available.

The optional workload has a six-second lease renewed by the sampling loop; it stops generating load if a provider blocks and fresh safety checks cease. The PowerShell launcher captures stdout, stderr and native exit codes directly; successful and failing child-process paths were exercised under Windows PowerShell. These safeguards do not replace the remaining hardware validation.

## First measured comparison

Run `run-20261112-223840-45f3eb` collected 90 paired samples over 180.65 seconds: baseline, light load, moderate load and recovery. DTS / CPU Package ranged from 45 to 81°C. No platform query errors or temperature-triggered load abort occurred.

The initial capture used independent two-second sampling and pulsed workloads (two/four workers at approximately 50% duty). Its median reference timestamp age was 1.98 seconds; HWiNFO's timestamp has only whole-second resolution. Timing and workload pulses can therefore explain some differences. These figures are observations of this acquisition method, not proof that a candidate uses a different physical sensor.

| Candidate versus DTS / CPU Package | Mean absolute difference | Median absolute difference | p95 absolute difference | Maximum absolute difference |
| --- | ---: | ---: | ---: | ---: |
| Intel raw participant 1 or 2, interpreted numerically as Celsius | 5.72 | 4 | 19 | 22 |
| Dell temperature 0 (Celsius) | 6.90 | 5 | 18 | 20 |

Intel participants 1 and 2 returned identical values in this run. Their units and source identity remain unproven. Even among the 33 samples where successive DTS references changed by at most 2°C, their p95 difference was 13; Dell temperature 0's was 15. **No direct temperature candidate has passed the DTS acceptance criteria.** A synchronized follow-up is required before attributing the mismatch to the providers rather than acquisition timing.

Both native fan channels returned changing, plausible responses:

| Dell channel | Minimum response | Maximum response | Zero responses | Query errors |
| --- | ---: | ---: | ---: | ---: |
| 0 | 0 | 3,464 | 5 | 0 |
| 1 | 0 | 3,696 | 5 | 0 |

These are raw fan-speed responses; RPM scaling and physical fan identity have not been independently verified. HWiNFO exported no RPM references, and the user confirmed that its sensor window shows neither fan. Reading both channels is demonstrated; a claim of HWiNFO-validated fan accuracy is not justified.

The full discovery sampler (two fans, eight Dell temperatures and the Intel query) took median 105.8 ms, p95 125.9 ms and maximum 139.5 ms per sample. Main sampling-thread CPU time totalled 453 ms over the run, excluding workload threads, WMI providers and firmware. This is not a measurement of total system overhead or SMM latency.

Raw samples, calculated statistics and a two-panel comparison plot are retained in the ignored run directory. The synchronized follow-up below addresses the acquisition-timing concern. No sensor integration or release publication has been performed as part of this investigation.

## Synchronized comparison and decision

Run `run-20261112-225446-18a76d` completed another 90 paired samples over 180.01 seconds, with direct queries immediately following detection of a new HWiNFO publication. It used one worker for light load and two for moderate load, with 50 ms work blocks separated by 1 ms yields. The phases contained 23 baseline, 13 light-load, 23 moderate-load and 31 recovery samples.

DTS / CPU Package ranged from 43 to 75°C. The median reference timestamp age fell to 0.70 seconds, including whole-second timestamp rounding; no reference publication changed during a direct query. No platform query errors or temperature-triggered aborts occurred. The capture process exited after the run, leaving no workload or platform sampler running.

| Candidate versus DTS / CPU Package | Mean absolute difference | Median absolute difference | p95 absolute difference | Maximum absolute difference |
| --- | ---: | ---: | ---: | ---: |
| Intel raw participant 1 or 2, interpreted numerically as Celsius | 4.02 | 2 | 12 | 22 |
| Dell temperature 0 (Celsius) | 5.94 | 5 | 14 | 18 |

Among the 43 samples meeting the steady-reference definition, p95 absolute difference was still 9 for both candidates, above the 5°C target. The Intel candidate had slightly better overall agreement with Enhanced / CPU Package (mean absolute difference 3.90, correlation 0.84) than DTS (4.02, correlation 0.78). That does not identify its source, but it provides no basis for calling it DTS. Dell temperature 0 visibly follows a smoother, delayed trace. No offset, scale or time shift was fitted to improve agreement.

**Decision: none of the tested direct temperature candidates is validated as the requested CPU DTS temperature.** Synchronization improved numerical agreement but did not produce an acceptable substitute. HWiNFO's exact DTS reference remains readable through shared memory; that is distinct from establishing a standalone Dell/Intel provider for the app.

The two fan channels again returned 90 valid responses each, with no missing/error responses: channel 0 ranged from 0 to 3,280 and channel 1 from 0 to 3,712, with four zero responses each. Across both runs there are 180 observations per fan channel. HWiNFO still supplies no fan reference. RPM accuracy, scaling and physical channel identity remain unverified.

Full direct-sampler duration was median 104.8 ms, p95 123.6 ms and maximum 136.7 ms. Main sampling-thread CPU time was 1,672 ms over 180 seconds, excluding load, WMI-provider and firmware work. The higher sampler CPU cost includes frequent shared-memory update checks used for this experiment; that polling scheme is not a recommendation for production telemetry.

### Work required before adding these readings to a release

- Establish a documented, independently validated DTS provider. Keep the tested firmware/Intel temperatures explicitly identified by their source; do not put them into a field labelled CPU DTS. Using HWiNFO as an optional provider or introducing a driver-backed native source would each need a separate integration decision.
- Obtain an independent RPM reference for both fans and identify the physical channels. Until then, treat the Dell readings as experimental, even though repeatable read access and changing values have been demonstrated.
- For any service integration, expose only fixed sensor getters/indices, serialize platform access, bound worker lifetime and polling frequency, and report unsupported/stale readings as unavailable. Preserve valid zero fan responses. Avoid exposing arbitrary WMI commands or raw driver operations to clients.
- Validate sleep/wake, provider restart, permissions, prolonged polling, and latency/power impact on this model before making the feature generally available. The pure parser tests and two short captures do not establish those behaviours.

The launcher also passed a bounded-timeout check: it terminated its own test child process, retained stdout and the exit code, and reported the timeout. No BIOS/fan-control writes or additional driver installations were used in either capture.
