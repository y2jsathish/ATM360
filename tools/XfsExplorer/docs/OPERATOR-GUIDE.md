# Operator guide

Colours: **green** healthy or connected, **amber** warning or busy, **red** error, **grey** unknown or not connected. The banner at the top is always visible: the tool is read-only.

## A normal visit (about 10 minutes)
1. **Environment** tab, *Capture environment*. Read the warnings. Typical ones: XFS DLL not found, a provider DLL that is missing, a logical service with an unknown class.
2. **Logical Services** tab, *Reload list*, then *Connect all*. Each row turns green (Connected) or red with the reason. A red row is a finding, not necessarily a fault of the tool.
3. **Device Status** tab (or the Cash Dispenser, Card Reader, Printer, PIN Pad and SIU tabs), *Read status*. Select a row to see four views of the same read: **Parsed** (what ATM360 will see), **Raw** (WFSRESULT header), **JSON**, **Hex** (the payload bytes).
4. Compare the Parsed view with the machine in front of you: is the door really closed, is paper really present? A mismatch is the most valuable finding there is.
5. **Events** tab, *Register for events*. Operate the machine only as your approved test plan allows; events appear live. *Pause* holds new events without losing them; *Resume* releases them. Search and the warnings-only filter work on what is shown.
6. **Certification** tab: fill in ATM model, firmware, ATM360 build, expected vendor, and your name, then *Run checks*. Review the four sub-tabs:
   - **Cases**: Pass, Fail, Manual or NotApplicable per case. *Manual* means the Explorer cannot decide it (it needs a physical action, a long run or a vendor document). *Pass* is an observation, not a certification.
   - **DN ProBase checklist**: environment checks specific to Diebold Nixdorf.
   - **ATM360 compatibility**: unknown status codes, undecodable statuses, unknown event codes. Anything listed here would also confuse the Agent.
   - **Wizard**: what is left to do.
7. **Reports** tab, *Export report package*. Send the whole export folder to the ATM360 team.

## Other tabs
- **Trace Viewer**: everything that happened in this visit, in order, including any blocked (read-only) attempts. Select a row for its detail.
- **Tools**: XFS error decoder (type `-43`), hex and structure inspector, and a pointer and memory viewer. The memory viewer reads this process only and checks that an address is readable before touching it.
- **Settings**: shows the safety policy, database and log locations, an XFS DLL override for discovery, and retention.

## Reading the result
- A *Fail* on GEN-003 usually means a field is blank: enter model, firmware and ATM360 build.
- *Unknown status code* in the compatibility report means the machine returned a value that the Agent's mapping does not know. Send the export; do not edit anything on the ATM.
- *Hex view empty with a note "not captured"* means the tool could not prove the memory was readable and therefore did not read it. This is deliberate.

## What the tool will never do
Dispense or retract cash, capture or eject a card, perform any PIN operation, run a transaction, or perform any financial operation. If something you did made the tool appear to do one of these, stop and report it: it would be a defect.


## Watch changes (Events tab)
The DN200V does not push card in/out events while the card reader is idle. Press **Watch changes on / off** after connecting: the Explorer reads the status of the card reader, dispenser, acceptor, sensors and printer once a second (WFSGetInfo, read-only) and adds a `STATUS_CHANGE` event for every difference (for example `Media: NotPresent → Present`). The first read of each device is a `STATUS_BASELINE`. Unchanged reads are not stored. Safe door and device-status events that the manager does push still arrive as normal events.
