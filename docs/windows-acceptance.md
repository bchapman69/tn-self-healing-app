# Windows acceptance checklist (Windows 11 test VM)

Run this on the Windows 11 test VM that is enrolled in Ninja. It covers every Phase 1 acceptance item in
`build-spec.md` and the Phase 3 items (task permissions and the offline network playbook).

Each item is tagged:
- **CI** means GitHub Actions on `windows-latest` already proves it on every push. Check the green run; do not repeat it by hand unless something looks off.
- **VM** means only the VM can prove it. Do these by hand.

## Before you start

- [ ] The CI run for the build you are testing is green. Download its artifact `tn-self-healing-win-x64`.
- [ ] Note whether the build is **signed** (the run summary says "unsigned build" if not). Unsigned builds fail closed: every script is refused. Steps 12 to 15 and 25 to 27 need a signed build.
- [ ] You have: the Ninja console, the Rewst dev environment, ConnectWise (Support Center Tier I), and a standard (non-admin) Windows user on the VM.
- [ ] Rewst has a device token for this VM, recorded against its Ninja device and company.
- [ ] The existing LogMeIn icon is on the desktop. It stays there.

## A. Install (Phase 1: install script)

1. **VM** In Rewst, run the install workflow for the VM (Ninja runs the package as SYSTEM, passing the token and the Rewst URL).
   Expect: the Ninja job succeeds and its output ends with `TNSH_INSTALLED_VERSION=<number>`. The token is not in the output.
2. **VM** Open File Explorer at `C:\Program Files\ThrottleNet\SelfHealing`.
   Expect: `TnSelfHealing.App.exe`, a `scripts` folder, `NetworkReset.ps1`, `Uninstall-TnSelfHealing.ps1`, a `logs` folder.
3. **CI / VM** Right-click the folder, Properties, Security, as a standard user: you can read and open files but cannot add or change any. (CI checks the exact ACL; this confirms it on a real user.)
   Expect: Users have "Read & execute" only. Administrators and SYSTEM have full control.
4. **CI / VM** Open `regedit` as admin, go to `HKLM\SOFTWARE\ThrottleNet\SelfHealing`.
   Expect: `DeviceToken`, `RewstBaseUrl` and, if you passed them, `SupportPhone`, `LogMeInPath`, all text values. As a standard user you can read the key but not edit it.
5. **CI / VM** Open Task Scheduler. Find `TN Self Healing Network Reset`.
   Expect: runs as SYSTEM, "Run with highest privileges", no triggers, one action running `powershell.exe` with `-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "C:\Program Files\ThrottleNet\SelfHealing\NetworkReset.ps1"`.
6. **CI / VM** Look at the public desktop.
   Expect: a "TN Self Healing" shortcut next to the LogMeIn icon. Double-clicking it, as the standard user, opens the app without a UAC prompt.
7. **CI / VM** Run the same install job again from Ninja (an update). CI proves the update on a runner; the Ninja rerun and the app-open case are VM-only.
   Expect: it succeeds with the same version line. If the app is open at the time, the job fails with `app in use, retry later` (exit 3), the app stays open and the old install is left whole. Close the app and retry.

## B. Footprint (Phase 1)

8. **CI / VM** Installed size: add up `C:\Program Files\ThrottleNet\SelfHealing` (right-click, Properties, "Size on disk" is higher than "Size"; use "Size").
   Expect: 30 MB or less. CI measures the published build; the VM confirms the installed folder.
9. **VM** Memory while open: open the app, go to the main screen, open Task Manager, Details tab, find `TnSelfHealing.App.exe`, read "Memory (active private working set)". Wait a minute.
   Expect: 100 MB or less on a real desktop. This is a different measure from CI, which reports the larger peak working set, so do not compare the two numbers directly.
10. **VM** Cold start: reboot the VM, log in, wait two minutes, start a stopwatch, double-click the shortcut, stop when the first screen is drawn.
    Expect: 2 seconds or less. Repeat three times; report the worst.
11. **CI / VM** No leftover process: close the window with the X button, wait 5 seconds, look in Task Manager (Details) for `TnSelfHealing.App.exe`, `powershell.exe` started by it, or `LogMeIn` processes the app started.
    Expect: none from the app. CI covers the fresh-launch case; the VM covers it after a real session.

## C. Signing (Phase 1: signature handling)

12. **VM** On a signed build, right-click `NetworkReset.ps1`, `Install-TnSelfHealing.ps1` and `Uninstall-TnSelfHealing.ps1` (in the package and in the install folder), Properties, Digital Signatures.
    Expect: each shows a signature from ThrottleNet's certificate, and "This digital signature is OK".
13. **VM** Install a **signed** build (CI run with the signing secrets). Run any playbook button end to end.
    Expect: the diagnostics script runs and its output appears as a ticket note.
14. **CI / VM** Break a script. As admin, open `C:\Program Files\ThrottleNet\SelfHealing\scripts\diag-collect.ps1` and change one character (or delete the signature block at the bottom). Run the playbook from the app.
    Expect: the script does not run; the session escalates to LogMeIn; the ticket note says the script was refused. Then reinstall to restore the file.
15. **VM** Install the **unsigned** CI build on a clean state.
    Expect: every playbook is refused and the session escalates (fail closed).

## D. Ticket lifecycle against the real Rewst dev environment (Phase 1)

16. **VM** Launch the app, pick the diagnostics playbook, confirm name, email and phone.
    Expect: exactly one ticket is created on **Support Center Tier I**, with source **User - Self Healing**, the right **company** (the VM's company) and the right **contact**. The ticket number is shown in the app.
17. **VM** Look at the ticket's notes while the playbook runs.
    Expect: one internal note per step, each 4,000 characters or fewer, no token and no file contents.
18. **VM** Answer **Yes** ("it's fixed").
    Expect: the ticket closes with a resolution note.
19. **VM** Start a new run, answer **No**.
    Expect: the ticket stays open, the LogMeIn calling card launches, and the LogMeIn session attaches to the **same** ticket. There is **no second ticket** for this session.
20. **VM** If `LogMeInPath` is blank or wrong, repeat step 19.
    Expect: the app shows the support phone number instead of crashing.
21. **VM** Unknown token: in `regedit` (as admin) change `DeviceToken` to a made-up value, start the app and run a playbook.
    Expect: Rewst rejects the call; no ticket is created. Put the real token back afterwards.

## E. Offline network reset (Phase 3: task permissions)

22. **VM** As the **standard user**, open a command prompt and run
    `schtasks /Run /TN "TN Self Healing Network Reset"`.
    Expect: "SUCCESS: Attempted to run the scheduled task". Then read
    `C:\Program Files\ThrottleNet\SelfHealing\logs\network-reset.log`: timestamped lines for the five steps and a note that a restart is needed to finish the Winsock reset. The PC does not restart.
    On a VM with a static IP, or where no DHCP server answers, `ipconfig /release` or `/renew` fails, the log shows `[ERROR]` for that step, the other steps still run, and the task's last result is 1 (not 0). That is intended: the network was not brought back. On a normal DHCP network expect last result 0.
23. **VM** As the same standard user, try each of these.
    - `schtasks /Change /TN "TN Self Healing Network Reset" /DISABLE`
    - `schtasks /Delete /TN "TN Self Healing Network Reset" /F`
    - Edit `C:\Program Files\ThrottleNet\SelfHealing\NetworkReset.ps1` (Notepad, Save)
    - Delete the log file.

    Expect: every one is refused with "Access is denied". (This is the Phase 3 item "a standard user can trigger the reset task but cannot edit the task or its script". CI proves the task's permissions and the folder ACL; only the VM proves them for a real standard user.)
24. **VM** Run the task twice in a row. (CI mocks the reset, so only the VM runs the real task.)
    Expect: both runs work; the log has two sets of lines.

25. **VM** Offline: make the PC unable to reach Rewst without giving the standard user admin rights. As an admin, disable the network adapter or break its DNS (set the adapter's DNS server to an address that does not answer); or unplug the cable or switch off the access point. Then sign in as the **standard user** and start the app.
    Expect: the main screen offers only "No internet or network". No other playbook button is shown.
26. **VM** Still as the standard user, pick "No internet or network" and confirm name, email and phone. The reset may bring the connection back by itself; if it does not, undo the break (re-enable the adapter, restore DNS, plug the cable back) yourself after the run.
    Expect: the app shows three steps in order: "Clearing the DNS cache", "Reconnecting Wi-Fi", "Resetting the network adapter". No UAC prompt appears. On a PC with no Wi-Fi adapter the second step logs `No Wi-Fi adapter; skipped` and does not fail. Once the connection is back, a ticket appears on **Support Center Tier I** within one minute. Its notes hold the log lines of all three steps, including the task's lines from `network-reset.log`. Its timestamps are those of the offline run (when the user started and finished it), not the time the ticket was created.
27. **VM** Repeat step 26 but leave the PC offline afterwards (adapter still disabled, or DNS still broken, and the reset cannot fix it).
    Expect: the app shows the support phone number, because LogMeIn cannot start either. The session is queued; re-enable the connection and confirm the ticket then appears within one minute.

## F. Uninstall

28. **VM** Run `Uninstall-TnSelfHealing.ps1` from Ninja as SYSTEM (or from an elevated prompt).
    Expect: output `TNSH_UNINSTALLED`; the install folder, registry key, scheduled task and desktop shortcut are gone; the LogMeIn icon is untouched. Running it again also succeeds.
29. **VM** In Rewst, disable the VM's token. (The uninstall script does not do this.) Start the app first (reinstall if you already uninstalled), then run a playbook.
    Expect: the call is rejected and the app escalates to the LogMeIn handoff.

## What only the VM can prove

Ninja SYSTEM install (1, 7), the real Rewst dev environment (16 to 21), a ticket on Support Center Tier I
(16), the LogMeIn handoff without a duplicate ticket (19), footprint on a real desktop (8 to 11),
the signed build (12 to 15), the standard-user task and file permissions (22, 23), and the offline network playbook (25 to 27).

## Sign-off

| Item | Result | Notes |
| --- | --- | --- |
| A. Install | | |
| B. Footprint | | |
| C. Signing | | |
| D. Ticket lifecycle | | |
| E. Offline reset | | |
| F. Uninstall | | |
