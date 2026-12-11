# SyncLantern for OneDrive

SyncLantern for OneDrive is a free, source-available Windows desktop utility for monitoring Microsoft OneDrive Personal synchronization. It provides deeper visibility into available synchronization activity, progress and potential problems, helping everyday users and developers make informed troubleshooting decisions.

![SyncLantern dashboard with a confirmed sync and a sample Outlook archive](docs/screenshots/dashboard.png)

Screenshots use demonstration data. See [active synchronization](docs/screenshots/active-sync.png), [potential stall and recovery guidance](docs/screenshots/attention.png), [Sync Report](docs/screenshots/sync-report.png), [file help](docs/screenshots/file-help.png), and [the CSV audit trail in Excel](docs/screenshots/csv-audit.png).

## Key features

- **Synchronization monitoring** shows available OneDrive client, queue, and file activity.
- **Potential stall detection** highlights known queues that have shown no observable change and flags files needing attention.
- **Job progress** shows reported percentages, transfer totals, and speeds when available. Historical readings carry their observation time.
- **Guided recovery** offers file-specific next steps, direct access to File Explorer, and manual OneDrive start or restart.
- **Sync Report and CSV audit trail** record observed file outcomes by date, including confirmed, waiting, and unverified results.
- **AI-assisted development workspace visibility** helps developers using Git, Codex, and Claude Code identify OneDrive delays that may leave shared files out of date.
- **Portable, download-and-run operation** starts from a Windows executable without a SyncLantern installer.

## Quick start

**Portable, Download-and-Run Application — No Installer Required**

1. Download and extract `SyncLantern-1.9.4.0-portable.zip` from the [GitHub Releases page](https://github.com/StinkEyeSyndicate/SyncLantern-for-OneDrive/releases). It contains the versioned executable, `SHA256SUMS.txt`, and the combined license. The same files are also available individually.
2. **Verify the download.** In File Explorer, open the extracted folder, type `powershell` in the address bar, and press **Enter**. Run `Get-FileHash -Algorithm SHA256 -LiteralPath '.\SyncLantern-for-OneDrive-1.9.4.0.exe'`. Compare the long value under `Hash` with the [published checksum](https://github.com/StinkEyeSyndicate/SyncLantern-for-OneDrive/releases/download/v1.9.4.0/SHA256SUMS.txt). Uppercase and lowercase letters are equivalent. If the values differ, stop and download a fresh copy.
3. For permanent use, paste `%LOCALAPPDATA%` into File Explorer, create `Programs\SyncLantern` if needed, and place the executable there. Another local folder, such as `C:\Tools\SyncLantern`, also works. Desktop and Downloads are suitable for a quick launch. Keep the permanent copy outside OneDrive-synced folders so you can open the monitor even when sync is unavailable.
4. Double-click the executable. Live monitoring requires the OneDrive Personal desktop app to be running and signed in. If OneDrive is closed, the dashboard shows **OneDrive stopped** and offers **Start OneDrive**. Open **Sync Report** to review observed file outcomes.

### Windows SmartScreen

**On first launch, Windows may show “Windows protected your PC.”** SyncLantern for OneDrive 1.9.4.0 is unsigned, so Microsoft Defender SmartScreen may flag it as an unrecognized app.

Verify the download using step 2 above. If the checksum matches and you trust the source, you can select **More info**, then **Run anyway**, if Windows offers it. If your organization blocks the app, ask your IT administrator. [Microsoft’s SmartScreen guidance](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/smartscreen-reputation)

To check the running version, open **Sync help**. You can also check the executable's **Properties** > **Details** in File Explorer.

### Shortcuts, upgrades, and removal

- **Desktop shortcut.** Right-click the executable in File Explorer and choose **Show more options** > **Send to** > **Desktop (create shortcut)**. Use the copy in your permanent folder as the shortcut target. [Microsoft desktop shortcut instructions](https://support.microsoft.com/en-us/windows/experience/personalization/customize-the-desktop-icons-in-windows)
- **Taskbar.** Launch SyncLantern, right-click its running taskbar icon, and select **Pin to taskbar**. [Microsoft taskbar instructions](https://support.microsoft.com/en-us/windows/experience/personalization/customize-the-taskbar-in-windows)
- **Upgrade.** Close SyncLantern, verify the newer download, and place the new versioned executable in your permanent folder. Recreate the shortcut or unpin and repin the new copy so it points to the new filename. You can keep or remove the older executable separately.
- **Remove.** Exit SyncLantern, delete its executable and desktop shortcut, and unpin it from the taskbar. Reports stay in `%LOCALAPPDATA%\SyncLantern\Reports`, per Windows user. To remove the reports too, first copy any CSVs you want to keep, then delete the `Reports` folder separately.

## Build from source

Clone this repository on Windows 11 and run `build.cmd` from its root. This script uses the Windows .NET Framework C# compiler and its WPF and Windows Forms libraries. It reads the included XAML and revision 006 icon and writes the executable to `bin\SyncLantern for OneDrive.exe`.

The legacy compiler assigns build identifiers and a PE timestamp. A fresh build can therefore have a different SHA-256 from the downloadable executable. Use the published checksum to verify the packaged executable.

Opening SyncLantern again brings its existing window forward. **Pin window** keeps it above other windows. **Show in Explorer** selects the file in its folder. **Sync folders** opens the monitored OneDrive folder or lets you choose a folder when several are available.

Pass a different output path to `build.cmd` to build alongside a running copy. The lantern icon appears in the window, on its Windows taskbar button, in Alt+Tab, and in the Windows notification area. Right-click the notification-area icon to open the dashboard, open Sync Report, or exit SyncLantern.

The approved application icon master is `assets/branding/SL-ICON-006-master.png`. The Windows icon `assets/branding/SL-ICON-006.ico` preserves transparency and sizes the lantern for small taskbar frames. See the [branding asset index](ASSET-INDEX.md) for the master and screenshots included with this release.

The status comes from OneDrive's registered Windows status provider. The monitor also reads file-level status from Windows and the current account's local OneDrive diagnostic report. The provider can report a count of changes without publishing filenames.

- **Green** shows **OneDrive backed up and synced** when the client confirms it is up to date.
- **Yellow** means work is active, queued, paused without a known queue, or still being checked.
- **Red** means the client stopped, reported an error, is paused or offline with a known queue, or a known queue showed no observable change for ten minutes. A possible stall is an inference from the counters and states the monitor can see.

The **Monitor checking** wheel and its timestamp show whether SyncLantern is still receiving status checks. It turns faster in green, slower in yellow, and stops at a red warning. If checks stop arriving for about 15 seconds, it displays **Monitor delayed**. Windows animation preferences are respected.

After a confirmed queue remains unchanged for **10 minutes** of monitoring, a dashboard warning and desktop prompt offer **Restart OneDrive** or a **15-minute reminder**. A change in the reported files, queue count, client phase, or transfer progress clears the warning and prompt. The popup closes after 30 seconds if ignored. A scheduled pause, network outage, service delay, or specific file error uses its own recovery guidance. Restarting is a manual action.

**Total, transferred, and remaining** use reported transfer byte counts. A timestamp identifies queue snapshots from diagnostics, and older totals are marked historical. Local file sizes appear in the Windows evidence summary and each file row. They are not used as job totals.

The job gauge shows a reported percentage or calculates completion from transfer bytes. A start marker identifies a reported 0%. When transfer details are unavailable, **Job progress** shows the available queue or file counts and explains the current state. Byte fields appear when totals are reported. Upload and download meters use rates reported by OneDrive, or estimate a rate from successive byte readings for the same files. A report's time identifies historical speeds. The colored activity bar counts the files shown in the list by state.

## Sync report

**Sync Report**, beside **File activity** and in the tray menu, opens a dated view of sync outcomes. Filter by **In sync**, **Waiting or active**, **Needs attention**, or **Unverified or excluded**. The default view shows the latest observed outcome for each file, plus OneDrive warnings. **All events** shows prior status changes. **Show in Explorer** selects the chosen file from the dashboard or report. If the file moved or was deleted, the button opens its recorded folder when that folder still exists. **Open CSV folder** opens `%LOCALAPPDATA%\SyncLantern\Reports`.

**In sync** appears when Windows flags a previously tracked file as in sync with the cloud. **Outcome unverified** means the file's activity cleared before that confirmation was seen. **Queue may be stalled** identifies a file that was still in the queue when no progress was observed. The CSV records observations while SyncLantern runs and contains local file paths. A sync confirmation does not verify file contents. If a synced file is damaged, OneDrive **Version history** can help locate an earlier copy. [Microsoft Cloud Files status flags](https://learn.microsoft.com/en-us/windows/win32/api/cfapi/ne-cfapi-cf_placeholder_state) · [Restore a previous version in OneDrive](https://support.microsoft.com/en-us/onedrive/restore-a-previous-version-of-a-file-stored-in-onedrive)

File icons use Windows file-type associations. Outlook data files use the installed Outlook icon when available. Files with a generic or unavailable association get a colored extension badge. The monitor resolves visible file types on a separate thread and caches the icons for the session.

When file-level status disappears, known files stay visible as **Last seen** for up to four minutes, separate from live counts. The last measured per-file and job progress carry their observation times. A delayed Windows status feed also leaves the last view visible and shows recovery guidance.

The OneDrive tray panel includes recent completed activity, such as items labeled **Uploaded**. This monitor shows the current published file states, last-seen files from this session, and optional advisories. A client-level change count can be available before any filenames are published.

**Details** separates pending Git metadata inside `.git` from the active queue and explains where the file flags came from. A percentage published by OneDrive appears even when byte totals are unavailable. Speeds from older reports display under **Last reported transfer speed**.

Outlook `.pst` and `.ost` advisories identify data files in monitored folders. **Show advisories** reveals those items alongside the current queue. **Read blocked by a file lock** means Windows returned a sharing violation when the monitor attempted to open the local file for reading. The monitor checks local Outlook data files and other eligible files with upload or error signals. It skips online-only placeholders for this check.

The **Outlook data files** summary counts the observed `.pst` and `.ost` files backed up and synced, queued, needing attention, or unverified. The green Outlook summary requires fresh file-level confirmations for every Outlook data file in the list.

The dashboard opens with **Details** expanded. Click **?** next to **Show in Explorer** for the file's observed status, its observation time, and suggested next steps. For example, a Windows sharing violation on an Outlook or Photoshop file suggests saving and closing the app using it so OneDrive can retry. An unverified Outlook file has no file-level sync confirmation. [Microsoft file-in-use guidance](https://support.microsoft.com/en-au/onedrive/troubleshoot-onedrive-error-this-file-can-t-be-synced)

## What can delay a sync

- Microsoft supports `.pst` files and syncs them less frequently. Large or open Outlook data files, open documents, many changes, and a recent sign-in or update can extend processing. [Microsoft guidance on processing changes](https://support.microsoft.com/en-us/onedrive/troubleshoot-onedrive-sync-issues-stuck-on-processing-changes)
- Microsoft documents restrictions for temporary files, names and paths, symbolic links and junctions, and a 250 GB per-file limit. The 300,000-item guideline is a standard performance recommendation with a higher limit available under specific public preview conditions. [Microsoft OneDrive limits](https://support.microsoft.com/en-us/onedrive/restrictions-and-limitations-in-onedrive-and-sharepoint)
- Local disk space, cloud quota, sign-in, and connectivity can also interrupt sync. Battery Saver and metered networks can pause it. The **Sync help** menu opens the corresponding Microsoft guides. [Sync troubleshooting](https://support.microsoft.com/en-us/onedrive/fix-onedrive-sync-problems) · [Pause and resume](https://support.microsoft.com/en-us/onedrive/how-to-pause-and-resume-onedrive-sync)

**Restart OneDrive** quits and reopens the client on demand. It leaves the PC running and reports whether the client reopened. **Start OneDrive** is available when the client is stopped.

## Windows compatibility

The portable executable requires Windows and .NET Framework 4.8 or later, including its WPF and Windows Forms components. It uses the Windows shell and Cloud Files APIs together with the installed, signed-in OneDrive desktop client. The download contains the application UI and icon. It needs no adjacent DLLs, source files, or build tools. It was tested on Windows 11 in the development environment. Windows 10 version 22H2 with .NET Framework 4.8 is expected to work and remains untested. The supported account scope is OneDrive Personal. OneDrive for work or school is outside that scope. Client-level details depend on the registered Windows Storage Provider status handler. Where available, Windows file signals and local OneDrive diagnostic snapshots provide additional evidence. [OneDrive system requirements](https://support.microsoft.com/en-us/onedrive/onedrive-system-requirements) · [.NET Framework requirements](https://learn.microsoft.com/en-us/dotnet/framework/get-started/system-requirements)

## Shared development workspaces

SyncLantern grew out of using ChatGPT, Codex, and Claude Code with project files shared through OneDrive. When workspace views diverged and GitHub pushes were interrupted, it was difficult to see what OneDrive was processing or which files needed attention. SyncLantern surfaces the available sync evidence for those workspaces. Git status, history, pushes, and AI workspace state still need their own verification.

## Privacy and support

SyncLantern reads local Windows and OneDrive status. Its CSV reports are stored on the PC and may include full local paths and timestamps. Review or redact reports before sharing. Sync status is based on the available provider and Windows evidence. File contents are outside the monitor's validation scope.

SyncLantern is an independent project. Microsoft does not sponsor, endorse, or support it. Microsoft and OneDrive are trademarks of the Microsoft group of companies. The application is provided AS IS, without warranty to the extent permitted by applicable law. Formal support, maintenance, and updates are outside the release commitment.


## License

David Carlson licenses his applicable copyrightable contributions under the MIT License with Commons Clause License Condition v1.0. SyncLantern is free to download and its source is available. The Commons Clause restricts selling the software as defined in the combined license. Third-party rights and terms remain applicable. [Complete license](LICENSE) · [Third-party notices](NOTICES.md)
