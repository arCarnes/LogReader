# WeezTail User Guide

Last updated: 2026-10-14

WeezTail is a Windows desktop tool for reading, filtering, searching, and tailing log files. This guide assumes the app is already running. For build and launch steps, see the [Developer Guide](./DeveloperGuide.md).

WeezTail can also let configured agents search the saved dashboard tree through its read-only MCP mode. Select **MCP Server** on the main toolbar for an in-app overview and local setup summary, then see [MCP Server: Getting Started](./McpGettingStarted.md) for Codex and Claude Code setup. The [MCP Log Server Guide](./McpLogServerGuide.md) covers selection rules, limits, and trust considerations.

## Main Layout

- Left pane: dashboard tree, including the `Ad Hoc` scope row
- Center: tab strip and log viewer
- Bottom workspace: `Search` and `Filter` under the active reader
- Bottom: status bar with the visible tab count and app version

The bottom search workspace is resizable with the splitter above it.

Pane shortcuts:

- `Ctrl+1`: toggle dashboards pane
- `F10`: toggle dashboards pane

The top toolbar contains the main file and view actions, including `Open Log Files`, `Bulk Open Files`, `Export View`, `Import View`, `Hotkeys`, and `Settings`.
You can also open the built-in shortcut reference from the toolbar `Hotkeys` button.

## Open Log Files

Open files by:

- Using `Open Log Files` from the toolbar (`Ctrl+O`)
- Using `Bulk Open Files` from the toolbar or `Bulk Open Files...` from the empty reader context menu
- Dragging and dropping files from Explorer
- Clicking a dashboard row to open its member files

`Bulk Open Files` opens an input dialog where you paste one file path or wildcard pattern per line, preview the results, and then confirm. Wildcards are supported in the file-name segment, such as `C:\logs\app-*.log`.

If a file is already open in the same scope, WeezTail activates the existing tab instead of opening a duplicate.

## Work with Tabs

The tab strip only shows tabs in the current scope:

- `Ad Hoc`: open tabs that are not assigned to any dashboard
- `Dashboard`: open tabs that belong to the selected dashboard, including date-shifted members when a modifier is active

Right-click a tab to:

- Pin or unpin it
- Close it
- Close other tabs
- Close all but pinned tabs
- Close all tabs

Pinned tabs are sorted before unpinned tabs in the current visible scope.

The strip also includes previous-tab, next-tab, and overflow buttons on the right for quick tab navigation when many files are open.

Tab shortcuts:

- `Ctrl+W`: close the selected tab
- `Ctrl+Left`: select the previous visible tab
- `Ctrl+Right`: select the next visible tab

## Read and Navigate Logs

Each tab shows log text in the configured monospace font.

Viewer behavior:

- Virtualized rendering for large files
- Vertical navigation with the custom scrollbar, mouse wheel, and `Up` / `Down` / `Page Up` / `Page Down` / `Home` / `End`
- Horizontal scrolling for long lines
- Copying selected lines with `Ctrl+C`

Tab toolbar actions:

- Encoding dropdown: `Auto`, `UTF-8`, `UTF-16`, `UTF-16 BE`, `ANSI`
- `Apply To All`: copy the selected tab's encoding choice to every open tab
- `Top`: jump to the beginning of the current view
- `Bottom`: jump to the latest lines in the selected tab
- `Auto-scroll (all tabs)`: keep open tabs pinned to the logical bottom as new data arrives

`Auto-scroll (all tabs)` is global. Turning it back on snaps open tabs to the bottom. Scrolling upward or opening a search result turns it off so you can inspect the current location without being pulled back down.

## Organize Dashboards and Folders

The dashboard area contains:

- `Ad Hoc`: a scope row for open tabs that are not assigned to any dashboard
- `Folder`: organizational only and can contain child folders or dashboards
- `Dashboard`: a leaf node that owns file memberships

### Create and Manage Items

- Use `+ Folder` and `+ Dashboard` above the tree for quick creation.
- Use row context menus for item-specific actions such as `New Folder Here`, `New Dashboard Here`, `Add Files...`, `Bulk Open Files...`, `Date Shift`, `Reload Dashboard`, `Move Up`, `Move Down`, and `Delete Item`.
- Use the tree background context menu for `Expand All Folders` and `Collapse All Folders`.
- Rename an item by double-clicking its name, then press `Enter` to save or `Esc` to cancel.
- Drag dashboards and folders within the tree to reorder them or move them under a different folder.

Folder and dashboard expansion is remembered across normal restarts, including empty groups. Renaming or moving an item preserves its expansion state. Expansion changes save in the background; an abrupt exit may lose the latest changes.

### Add and Remove Dashboard Files

- Use `Add Files...` on a dashboard row to pick files from a file dialog.
- Use `Bulk Open Files...` on a dashboard row to paste one file path or wildcard pattern per line and preview the results before saving them.
- Dashboard member files appear under the dashboard in the tree.
- Missing member files stay listed and show `File not found`.
- Membership changes update the tree before file status checks finish. New or changed paths show a checking indicator while their status is refreshed in the background; `Reload Dashboard` requests a full refresh.
- Drag a dashboard member file onto another member row to reorder it, or onto another dashboard row to move it between dashboards.
- Right-click a member file for `Set Display Name...`, `Reset Display Name`, `Copy Full Path`, `Open File Location`, `Reload Dashboard`, `Reload File`, or `Remove from Dashboard`.
- A display name belongs to the file ID and is shared across every dashboard containing it, open tabs, and MCP results. Naming actions apply only to the clicked file, even when multiple members are selected.
- Leave the name blank or use `Reset Display Name` to restore the filename. Names may repeat; IDs and paths still identify the files.
- Custom names take precedence over the full-path label preference. Hover to see the actual path. Date shifts retain the custom name while showing the effective file path in the tooltip.
- Right-click an `Ad Hoc` member file for `Copy Full Path`, `Open File Location`, or `Close Tab`.

### Switch Scope

- Click a dashboard row to open its member files and make that dashboard the current scope.
- Click the `Ad Hoc` row to return to unassigned open tabs.
- Clicking a folder clears the active dashboard scope without opening files.
- The status bar shows the visible-tab count versus total open tabs and the app version.
- Right-click the `Ad Hoc` row for `Date Shift` and `Clear Ad Hoc Files`.

### Read While a Dashboard Loads

The selected file shows a window of log rows as soon as it can be read. The scrollbar can jump across the file immediately. The status bar shows the captured file size. Auto-scroll opens at the newest rows. A manual view can start at the beginning or restore its saved position.

Search and filter scan the requested content when you run them. Opening, scrolling, and following the end use bounded reads.

WeezTail expects log writers to append data, truncate the file, or replace it during rotation. A same-size edit inside existing content can escape the reader's change checks. Use `Reload Dashboard` to read the file again from disk.

You can switch dashboards during loading. The visible dashboard takes priority, and earlier work continues in a bounded background queue. A small spinner beside a dashboard name shows pending work. A background dashboard receives one gentle highlight fade when all its files finish and at least one is readable, even if other files failed. Completion keeps your current selection and row order. Windows animation preferences also apply to these cues.

While a saved filter is being restored, the tab waits for the matching rows. Valid manual positions are retained, and auto-scroll follows the end. `Unload Dashboard` closes its tabs, releases its file sessions, and clears its search, filter, and recent-tab state. `Reload Dashboard` refreshes the membership and opens the files again with fresh sessions. Other dashboards keep their own sessions.

### Search the Tree

Use the dashboard filter box above the tree to filter folders and dashboards by name.

Filtering temporarily expands matching branches. Clearing the filter restores the expansion state from before filtering, including discarding expansion toggles made while the filter was active.

### Date Shift

Use `Date Shift` from a dashboard row or the `Ad Hoc` row to apply one of the built-in modifiers:

- `T-1`
- `T-2`
- `T-3`
- `T-4`
- `T-5`
- `T-6`
- `T-7`

The modifier uses the ordered date rolling patterns from Settings for ordinary files. Files that follow a daily filename use their saved date format for the requested day. When a modifier is active, the dashboard or `Ad Hoc` label shows it until you clear the modifier from the same `Date Shift` menu. If the dashboard has no followed files and no date rolling patterns are configured, the menu shows a setup message instead of the `T-1` to `T-7` actions.

## Search and Filter

The bottom search workspace stays available under the reader. It contains `Target` controls for search and filter, `Source` controls for search, the primary search input, a results list, and a collapsible `Filter` section.

Shortcuts:

- `Ctrl+F`: focus the active `Search` or `Filter` box
- `Enter` in the search box: run the current search
- `Enter` on a selected search result: navigate to that hit
- `Enter` in the filter query box: apply the current filter

### Saved queries

Use `Saved` beside either query box to save the current text with an optional name. Saving the same text again offers to rename the existing entry. Click `Saved` again to close its menu.

In `Manage saved queries…`, you can switch entries while editing. `Delete` removes the selected query as soon as you confirm. `Save` applies edits to the remaining queries. `Cancel` discards unsaved edits and keeps confirmed deletions.

Both menus use the same library across dashboards. Selecting an entry fills that box only. Review the current options, including `Regex` and `Case`, then press `Enter` to search or apply the filter.

The fully portable ZIP stores the library in `Data\saved-queries.json` beside the executable. MSI, AppData and shared installations use `%LOCALAPPDATA%\WeezTail\saved-queries.json`. Anyone with access to the file can read the plain text. Dashboard and settings exports exclude it.

Each save replaces the entire library. If you edit it in two Windows sessions, one save can overwrite the other. Overlapping saves can also fail or save edits from the other session.

### Search

Search and Filter share the top-row controls. `Target` applies to both search and filter; `Source` controls search mode.

Target:

- `Current tab`
- `All open tabs`, which means all tabs currently visible in the active scope

Source modes:

- `Disk`: searches current on-disk content and finishes
- `Tail`: monitors only newly appended lines

Search controls:

- Match options: `Regex`, `Case`
- Actions: `Search`, then `Cancel` while a search is running or `Clear` when the panel is idle
- `Monitor New Matches`: appears after a disk search and continues watching the files included in that search for new matches

Search summary text appears in the `SEARCH RESULTS` header instead of repeating under the search controls.

When a search collects **more than 100,000 matching lines** across all files, WeezTail pauses at the next check. Several files can be searched at once, so the count may be higher when the warning appears. Each matching line counts once, even if the search term occurs several times on it.

- **Continue searching** keeps the results and resumes the search. Your per-file limit still applies. Approval carries over when you stop and restart monitoring the same results. A fresh search resets approval.
- **Stop and clear results**, closing the warning, or pressing `Esc` stops the search or monitor and clears those results. Your query and options stay in place so you can narrow the search and try again.

Results are grouped by file and shown as one row per matching log line. Matching text is highlighted inside the full line. Double-clicking a result or pressing `Enter` on a selected result opens that file, jumps to the matching line, and leaves auto-scroll off while you inspect the result.

You can also:

- Double-click a result to navigate to it
- Press `Ctrl+C` in the results list to copy selected result lines
- Right-click a file header or matching line and choose `Copy Current Result Set` to copy all matching lines from that file
- Choose `Copy All` in the results header to copy matching lines from every file, including collapsed groups, in result order
- Use the results context menu to collapse the current result set or all result sets

Copy includes the full text of each matching line in the results, up to the configured result limit. If a long line was shortened for display, WeezTail verifies and reads its original byte range. If the original row is unavailable, the clipboard retains its prior contents. Rerun the search to refresh the results.

For copies of **25 MB or more**, WeezTail shows the number of lines and estimated clipboard size before retrieving full lines. The estimate includes the complete text and line breaks in UTF-16. At **100 MB or more**, the same dialog warns about memory use. Choose `Copy anyway` to proceed or `Cancel` to keep the clipboard unchanged. The results header shows “Copying results…” while WeezTail prepares the text. Even small copies can take time if they need many reads from a network share.

Visible search output is tied to the current tab, scope, target, and source mode. If that context changes, WeezTail clears the visible result list and shows a short status instead of leaving stale results on screen. Returning to the original context can restore the cached results for that scope.

### Filter

Filtering lives in the collapsible `Filter` section in the same bottom workspace. It uses the shared `Target` controls above it, and filter applications always build from a snapshot of the current tab or scope while continuing to merge matching tail lines as new data arrives.

Filter behavior:

- `Current tab` applies to the selected tab only
- `All open tabs` applies across all tabs currently visible in the active scope
- Builds the filtered view from the current tab or scope snapshot
- Keeps filtered results updated as new tail lines arrive
- `Invert` shows lines that do not match the text or time criteria
- Uses the app's timestamp parser for optional `From` and `To` values
- Supports `Regex` and `Case`

Actions:

- `Apply`
- `Clear Tab Filter` or `Clear Open Tabs Filter`, depending on the current target

Notes:

- You must have a selected tab when the target is `Current tab`.
- You can apply a filter with query text, a time range, or both.
- Timestamp fields accept ISO-8601, `yyyy-MM-dd HH:mm`, `yyyy-MM-dd HH:mm:ss`, fractional-second variants, `HH:mm`, and `HH:mm:ss`; omitted seconds and fractional seconds default to zero.
- If either timestamp is time-only, WeezTail compares by time of day; if both timestamps are present, both must use the same date/time style.
- While a filter is active, the tab shows only matching lines.
- When `Invert` is enabled, the tab shows the lines outside the matching set instead.
- Scope filters stay active until you explicitly clear them, and clearing always follows the current target.
- `Enter` in the filter query box applies the current filter.
- Current-scope filtering can surface per-file warnings when some files cannot fully participate in the requested filter.
- If a time range is set and the selected file has no parseable timestamps, the filter status explains that instead of silently showing no matches.

### Time Range

`All time` is the default. Select it and apply to remove the time restriction while keeping your text filter.

Choose `Last 5 minutes`, `Last 15 minutes`, `Last 30 minutes`, `Last hour`, `Last 4 hours`, or `Today`. Apply captures the computer's current time once for all targeted tabs. Today starts at local midnight. The interval shown beside the preset stays fixed as new lines arrive. Apply again to refresh it.

For example, applying `Last 15 minutes` at 10:00 selects 09:45 through 10:00. Switching to `Custom…` copies those exact endpoints for editing, even if several minutes have passed. Presets require dated log entries.

In `Custom…`, type or paste a timestamp, or open the picker beside either field with the button or `Alt+Down`. Choose the date and time, then select `Set` to update the field. `Cancel` discards picker edits. Leave either field empty for a one-sided range. Select `Apply` to filter the log.

For logs with only times, turn off `Include date`. This compares clock times on any day, including entries without a date. To filter across midnight, use dated endpoints.

## Live Tailing and Rotation

Open tabs are monitored for file growth and rotation:

- New data updates line counts and the viewport when auto-scroll is enabled
- Rotation or truncation reloads the tab
- Previously opened dashboards check for changes and update their active tail filters every 30 seconds. Returning to a dashboard catches up and refreshes its selected viewport. Files shared with the current dashboard use the faster polling rate.
- `Tail` searches continue monitoring until you cancel the search
- `Monitor New Matches` keeps watching the files from a completed disk search until you turn it off, clear results, or the file context changes

## Settings

Open settings from the toolbar `Settings` button.

Available settings:

- Default open directory
- Log font family and size (`Consolas`, `Cascadia Mono`, `Cascadia Code`, `Lucida Console`, or `Courier New`, size 8-18)
- Dashboard file labels, including showing full paths when space allows
- Under General, **Max results per file** limits matching lines in each file for new searches and monitoring sessions. The default is 10,000. Enter 0 for unlimited results. Large result sets can use substantial memory.
- Search result match highlighting, including enablement and highlight color
- Line highlight rules
- Date rolling patterns

Highlight rules support:

- Enabled toggle
- Text or regex pattern
- Case-sensitive matching
- Preset or custom color selection
- Recent custom colors, with an option to clear the recent-color list

Rules are evaluated in order, and the first match wins.

Use `Import...` and `Export...` in the Settings window to move settings between installs. Settings exports include the default open directory, log font choices, dashboard label preference, the per-file search limit, search match highlighting, line highlight rules, recent custom colors, and date rolling patterns.

Import loads the selected settings into the open Settings window. Click `OK` to save and apply them, or `Cancel` to discard the imported values.

## Date Rolling Patterns

Open `Settings` and use the `Date Rolling Patterns` section.

- Each pattern has a required `Name`, plus `Find` and `Replace` values. `Find` uses case-insensitive literal matching by default.

- Check `Regex` to interpret `Find` as a .NET regular expression against the full path. For example, `\.log$` with `.log.{yyyyMMdd}` changes `service.LOG` to `service.log.20261201` for December 1, 2026. Every match is replaced with the date-expanded `Replace` text. Dollar signs are literal, so `$1` stays `$1`.
- `Replace` must include at least one date placeholder such as `{yyyyMMdd}` or `{yyyy-MM-dd_HHmmss}`.
- Placeholders use standard .NET / C# date format strings inside braces.
- Invalid names, regular expressions, or placeholder syntax are highlighted in the dialog and must be fixed before saving.
- Patterns are tried from top to bottom, so the list order defines fallback precedence.
- Use the arrow buttons to reorder patterns.
- These patterns power the dashboard and `Ad Hoc` `Date Shift` actions.

## Follow a Daily Filename

Right-click a dashboard file and select **Follow Daily Filename...**. WeezTail detects dates in `yyyyMMdd`, `yyyy-MM-dd`, `yyyy_MM_dd`, and `yyyy.MM.dd` formats. If it finds more than one date, choose the one that changes each day. For other formats, choose **Select manually…**, select the date characters in the filename, and enter a matching .NET format, such as `dd-MMM-yyyy` for `02-Dec-2026`.

Check the Today and T-1 previews, then select **Follow**. The setting applies to every dashboard using that saved file. **Stop Following Daily Filename** restores the saved path for Today.

Open dashboard tabs switch to the new date on the next lifecycle check, typically within 30 seconds. If the writer has yet to create the file, the dashboard shows it as missing and an open tab retries. Ordinary files use their saved path for Today and any matching archive rules for historical dates.

## Import and Export

Dashboard views can be exported and imported as JSON from the main toolbar.

- Default import and export folder:
  - Portable ZIP: `Data\Views` beside `WeezTail.exe`
  - AppData ZIP: `%LOCALAPPDATA%\WeezTail\Data\Views`
  - MSI install: `<selected storage folder>\Data\Views`
- Import can prompt you to export the current dashboard tree first.
- Import replaces the current saved dashboard tree with the selected view.
- Version 3 view exports include daily filename settings. Earlier view imports preserve locally configured daily following.
- Version 2 and later view exports include custom file display names, including explicit resets for unnamed files. Imported names replace local names for matching files; older version 1 views preserve local names. Imports require a WeezTail version that supports the exported schema.
- UNC paths in imported views are allowed.
- Relative, drive-relative, and device-prefixed paths trigger a trust warning before import.
- Malformed import files show an error dialog.

Settings can be exported and imported separately from the Settings window. The default settings import and export folder is `Data\Settings` under the current storage root. Settings import does not replace dashboard views or the known log file catalog.

## Saved Data

WeezTail saves its dashboard tree, known file catalog, and settings under the app data folder for the current install mode.

On the next launch:

- Settings and dashboards are reloaded.
- Missing dashboard member files stay registered and continue to show as missing.
- Open tabs are not reopened automatically.

## Keyboard Shortcuts

| Shortcut | Action |
|---|---|
| `Ctrl+O` | Open log file(s) |
| `Ctrl+F` | Focus the active `Search` or `Filter` box |
| `Ctrl+C` | Copy selected viewer lines or selected search hits |
| `Ctrl+Left` | Select previous visible tab |
| `Ctrl+Right` | Select next visible tab |
| `Ctrl+W` | Close selected tab |
| `Ctrl+1` | Toggle dashboards pane |
| `F10` | Toggle dashboards pane |
| `Enter` (search box) | Execute search |
| `Enter` (search results) | Navigate selected hit |
| `Enter` (filter query box) | Apply filter |
| `Esc` (rename text box) | Cancel rename |
