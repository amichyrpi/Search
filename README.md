# Search for Windows

A small, fast, quiet web browser for Windows. This is the Windows port of [Office Commun](https://officecommun.com)’s Search, built with C# and WebView2.

![Search for Windows with a left sidebar and the original Office Commun homepage](.github/screenshot-windows.png)

**[Download Search for Windows](https://github.com/amichyrpi/Search/releases/latest)** · [Build for Windows](#building-it) · Windows 10 version 2004 or later and Windows 11 · x64 and ARM64

Check **Settings > System > About > System type** in Windows. Run `SearchInstall-x64.exe` for an x64-based PC or `SearchInstall-arm64.exe` for an ARM64-based PC. The installer sets up Search for your account.

**Moving from a Windows beta?** Run the stable installer once over your existing installation. Older betas only look for beta updates. After that, Search checks for stable releases automatically.

Search uses the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) and [WebView2 Evergreen Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/#download) installed on your PC. If either is missing, install the version for your processor.

---

## What it is

A row of tabs down the left or across the top, and the page. Press `Ctrl+L` to type an address or a few words. Press `Ctrl+S` to fold the sidebar away when you want the whole window for the page.

On first launch, **Welcome** lets you bring over bookmarks and history, choose where tabs go and try **Set Up Like Arc**. You can undo that preset or skip setup. To return to it later, right-click Search in the Windows notification area and choose **Welcome…**.

Press `Alt+F` for the Search menu or `Ctrl+,` for Settings. The tray menu also opens Settings, bookmarks, history, downloads and private tabs. Choose **Exit Search** there to close the app.

## What it does

- **One field.** Search completes addresses from your history. Turn on **Settings › Browsing › Suggestions from your search engine** for live suggestions. Set a second engine for `Shift+Enter` if you use two.
- **Tabs that stay out of the way.** Drag a tab into the pin grid. By default, pins show site icons. Choose **Letters** under **Appearance › Tabs show** to see initials instead. `Ctrl+K` finds an open tab by name.
- **A narrow sidebar.** Drag the column inward for an icon strip. Back, Forward and Reload stack below Search’s Windows-style caption controls. Older Windows profiles get these controls back once. To hide them, turn off **Back, forward and reload in the strip** in Settings. When the address bar is above the page, its navigation buttons stay there.
- **Move a tab between windows.** Drag an unpinned tab outside Search to open it in a new window. Drop it back among the tabs of another window using the same sign-ins and privacy mode.
- **Reading progress.** Turn on **Appearance › Show how far you've read** to fill the active tab as you scroll. It starts off.
- **High-refresh displays.** Under **Browsing › Advanced › Pages at 120 Hz**, choose **On power** or **Always** to let WebView2 present every available frame. The default is **Never**. The actual frame rate depends on your display and PC.
- **Keep an important site running.** Enable **Keep selected sites awake** in **Settings › Tabs**. Open the site card with `Ctrl+I` and choose **Keep this site awake**. Other tabs can sleep when idle.
- **Up to four pages side by side.** Press `Ctrl+Alt+N` to open a blank pane beside the current page. To use pages you already have open, Ctrl-click two to four tabs first. Drag a divider to resize the panes or double-click it to give both sides equal room.
- **Spaces and profiles.** Give each project its own tabs, pins and color. Spaces in one profile normally share sign-ins. Choose **New space with separate sign-ins…** when you need two accounts on the same site.
- **Reading mode.** `Ctrl+Shift+R` puts the article on its own with controls for type size and appearance. Open a local Markdown file with `Ctrl+O` to read or edit it.
- **Hide a distraction.** Press `Ctrl+Shift+H` and click a banner to hide it, or drag it to move it. Enable **Resize with Hide Elements** to pull its right or bottom edge. Search remembers changes for the site. Press `Ctrl+Shift+U` to review them.
- **Style a site.** Open the site menu beside the address and choose **Edit Site Style…**. Preview your CSS as you type. **Done** keeps it and **Clear** removes it.
- **Built-in blocking.** Shield starts on. It blocks known third-party trackers, filters popup destinations and hides ad slots in pages and embedded frames. You can pause it for one site or add your own filters under **Privacy**.
- **Video that follows you.** `Ctrl+Shift+P` floats a video above other windows. Choose Search’s own resizable player or picture-in-picture under **Browsing**.
- **Saved sign-ins.** On a regular HTTPS page, choose **Manage saved login for this site…** from the Search menu. Search keeps accounts separate by profile and site origin. Click an empty sign-in field to choose a saved account, or choose **Fill saved login** with the password field focused. On Windows 11 you can require Windows Hello before filling.
- **Strong passwords.** Enable **Offer to save sign-ins** and **Fill in sign-ins**, then turn on **Suggest strong passwords**. Click an eligible new-password field on an HTTPS page to get a suggestion.
- **Saved addresses and cards.** In **Passwords**, turn on **Addresses and cards saved in Search** and choose **Manage addresses and cards…**. Search protects saved addresses with your Windows account. Choose a suggestion on a regular HTTPS page to fill related empty fields. Shift-click to fill just one address field. Add payment cards manually. Search asks for Windows Hello when adding or editing a card and can reuse a fill approval for one minute in the same window, profile and HTTPS origin. Select a card for each fill. Payment fields in embedded frames and security codes are left alone.
- **Verification codes.** Enable **Passwords › Offer codes from Messages**. Copy a code from Phone Link or another messaging app, then right-click an eligible one-time-code field and choose **Paste copied verification code**.
- **Light, dark or Windows’ own setting.** Pages open in a rounded card by default. Choose **Edge to edge** in **Appearance** to remove the gap. Turn on **Glass** to blur the desktop behind the tabs and frame. Choose **Frosted** for a diffuse blur or **Liquid** for a clearer tint and a highlighted rim. Use **Dark layer** to dim a bright desktop without changing the space color. **Transparency** controls the space tint. With spaces enabled, adjust it in the space’s **Color…** menu. Under **Appearance → Tabs**, turn on **Liquid Glass tab** to move a translucent highlight between tabs, even with window glass off. **Glass on pinned squares** controls whether it also follows plain pins. Turning off Windows transparency effects keeps the frame opaque.
- **A background for new tabs.** Choose a solid color, a gradient or your own picture under **Themes**. A fresh profile starts with a plain background.
- **Bookmarks, history and downloads.** Each has a searchable view. Press `Ctrl+Alt+B`, `Ctrl+Y` or `Ctrl+Shift+J`. Downloads can open in a floating list, a side panel or a tab.
- **Extensions.** In **Settings › Extensions**, choose **Open the Store** and select **Add to Search** on a listing. You can also paste a Chrome Web Store link or extension ID and choose **Add**, or choose **Load unpacked** for a local folder. Press `Ctrl+Alt+E` to open the extensions menu. In a separate sign-in space, use **Link** to share toolbar pins and update notices with a matching extension in your personal profile. Each copy keeps its own data, permissions and update approval. Compatibility depends on which Chromium APIs WebView2 supports.
- **Docked Web Inspector.** Turn on **Enable developer tools** in **Settings › About**. Press `F12` to open the inspector below the page. Use its menu to dock it on either side. Drag the divider to resize it. Search remembers the bottom height and side width separately. Use **Sources** to search the current file or all loaded resources. With **Developer Tools Lite** enabled, press `Ctrl+Shift+M` to try a device size. With **Full** enabled, press `Esc` to open the drawer for rendering diagnostics, network throttling and request blocking. Enable **Lite** too for the Sensors tab on regular webpages. Closing the inspector clears these overrides.
- **Extension site access.** Open an extension’s site access card to review its requested hosts. You can remove individual optional grants when WebView2 reports them separately. An extension may request a previously approved site again without a new prompt. Disable the extension to stop it across the profile.
- **Extension panels.** With Developer Tools Full enabled, open the drawer on a regular web page and choose **Extensions**. This tab appears when an enabled extension provides a developer tools page. Selecting **Open** lets that extension inspect and run code on the page if it has access to the site. **Stop**, navigating to another document, or closing the inspector ends the session.
- **Network conditions.** Use the drawer to test a custom connection speed, change the user agent, turn off cache or adjust encoding and image formats. Search remembers custom speed profiles and Network column layouts in regular windows. Closing the inspector clears active overrides.
- **Breakpoints.** In **Sources** open **Breakpoints** to pause on caught or uncaught exceptions, or on XHR and fetch requests matching part of a URL. Leave the URL blank to pause on every request of either kind. In **Elements**, right-click a node and choose **Break on** to inspect changes to attributes, changes inside the subtree, or removal of the node.
- **Coverage.** Choose **Reload** in Coverage to start recording. **Update CSS** shows used and unused styles while the page is running. Stop recording to see JavaScript results. Double-click a row to open the source. **Export** saves available JavaScript source text and executed ranges as JSON. Review the file before sharing it because it includes page code.

## Updating Search

Search checks GitHub for stable releases at startup and hourly. It verifies the update for your processor against GitHub’s SHA-256 digest and installs it while you browse. Search restarts automatically after installation when it can restore your session safely. If you have a download, private tab or unsaved work, finish up and choose **Restart** in **Settings › About › Windows updates**. To update manually, turn off **Install updates automatically** there and choose **Update Search** when a release is available. If a new build exits with an error before opening its first window during an automatic restart, Search tries the previous installation. You can retry that build manually in **Windows updates**.

## What it doesn't do

- You don’t need a Search account. Optional folder sync uses a folder you choose and manage.
- Some features are still in progress. The [Windows parity report](WINDOWS-PARITY.md) lists what works, what has been tested and what remains partial.

## Privacy, concretely

By default, Search keeps its data under `%LOCALAPPDATA%\Search`. To start with an independent data folder, run `.\Search.exe --data-dir "D:\Search-Test"` from the extracted folder in PowerShell.

| What | Where it is | Who can access it |
| --- | --- | --- |
| Saved Search logins | `SavedLogins\`, protected with Windows Data Protection for the current user | Search uses your Windows account to unlock these files. Its optional Hello check applies to Search’s fill command. WebView2 and extensions manage their own autofill. |
| History, bookmarks, open tabs and preferences | Local JSON files, including `library-*.json`, `session.json` and `preferences.json` | Anyone with read access to that data folder. |
| Cookies and site storage | Profiles inside `WebView2\` | Sites use their own storage. You can opt to share a site’s sign-in cookies across spaces in the same profile. |
| Extensions | Store packages under `Extensions\`, unpacked extensions in the folders you chose, and extension data in WebView2 | Extensions can access pages and data within their granted permissions. |
| Folder sync | The folder you select under **General › Sync devices through a folder** | People and devices with access to that folder can read and change synced settings, bookmarks, pins and spaces. Choose a trusted folder. |
| Search suggestions | Off by default. When enabled, eligible partial queries leave Search as you type in regular tabs. | Your chosen engine’s suggestions service. |
| Verification codes | The Windows clipboard | Search reads the copied code when you choose the paste command. It doesn’t read your conversations. |
| Windows updates | The desktop app checks public releases and fetches an x64 or ARM64 update when enabled or requested. | GitHub receives your IP address and the Search updater user agent. |

A **private tab** (`Ctrl+Shift+N`) uses WebView2 InPrivate browsing. Search leaves private tabs out of saved sessions and browsing history. Files you download stay on disk. Under **Tabs**, you can choose to open private tabs in a separate window.

## Keyboard

These are the Windows defaults. To change a command or assign one that starts without a shortcut, open **Settings › Keyboard & Mouse › Shortcuts**.

| Action | Shortcut |
| --- | --- |
| Search menu · Settings · Exit Search | `Alt+F` · `Ctrl+,` · `Ctrl+Q` |
| New window · Close window · Full screen | `Ctrl+N` · `Ctrl+Shift+W` · `F11` |
| New tab · New private tab · Close tab · Reopen closed tab | `Ctrl+T` · `Ctrl+Shift+N` · `Ctrl+W` · `Ctrl+Shift+T` |
| Focus the address · Switch tab by name · Duplicate tab | `Ctrl+L` · `Ctrl+K` · `Ctrl+D` |
| Delete the previous word · Delete to the start of the address | `Ctrl+Backspace` · `Ctrl+Shift+Backspace` |
| Next or previous tab in the switcher | `Ctrl+Tab` · `Ctrl+Shift+Tab` |
| Previous or next tab by position | `Ctrl+Shift+[` · `Ctrl+Shift+]` |
| Select a tab · Select a space when Spaces is on | `Ctrl+1` through `Ctrl+9` · `Ctrl+Alt+1` through `Ctrl+Alt+9` |
| Back · Forward | `Alt+Left` or `Ctrl+[` · `Alt+Right` or `Ctrl+]` |
| Reload · Reload from origin | `Ctrl+R` · `Ctrl+Alt+R` |
| Move tabs to the side or top · Fold or show tabs | `Ctrl+Shift+S` · `Ctrl+S` |
| Split or separate tabs · Focus previous or next pane | `Ctrl+Alt+N` · `Ctrl+Alt+Left` · `Ctrl+Alt+Right` |
| Bookmark this page · Show bookmarks | `Ctrl+Shift+B` · `Ctrl+Alt+B` |
| History · Downloads · Passwords · Extensions | `Ctrl+Y` · `Ctrl+Shift+J` · `Ctrl+Alt+L` · `Ctrl+Alt+E` |
| Copy address · Copy clean link · Paste and go | `Ctrl+Shift+C` · `Ctrl+Alt+Shift+C` · `Ctrl+Shift+V` |
| Site card · Reading mode · Float video | `Ctrl+I` · `Ctrl+Shift+R` · `Ctrl+Shift+P` |
| Hide elements · Review hidden elements | `Ctrl+Shift+H` · `Ctrl+Shift+U` |
| Darken this site · Pause darkening everywhere | `Ctrl+Shift+D` · `Ctrl+Alt+Shift+D` |
| Find · Next match · Previous match | `Ctrl+F` · `Ctrl+G` · `Ctrl+Shift+G` |
| Open file · Print | `Ctrl+O` · `Ctrl+P` |
| Zoom in · Zoom out · Actual size | `Ctrl+=` · `Ctrl+-` · `Ctrl+0` |
| Web Inspector · Console · Inspect element | `Ctrl+Shift+I` · `Ctrl+Alt+J` · `Ctrl+Alt+C` |
| Developer Mode for this site · Toggle docked Web Inspector | `Ctrl+Alt+Shift+I` · `F12` |
| Device Toolbar with Developer Tools Lite enabled | `Ctrl+Shift+M` |
| Send feedback | `Ctrl+Shift+F` |

Hold Ctrl while pressing Tab to keep the switcher open. While it’s open, `Ctrl+W` closes the selection, `Ctrl+R` reloads it and `Ctrl+M` toggles mute. Release Ctrl to switch. On a page, Tab moves between links and form fields.

In Split View, `Ctrl+W` closes the focused page. Press `Ctrl+Alt+N` again to separate the panes and keep the pages open. `Ctrl+Z` can undo the last split or resize.

Under **Keyboard & Mouse**, turn on **Peek at a link** and Shift-click a link to preview it. You can change the modifier there. To bring up the address field from another app, enable **Open the address field from any app** and choose a **Launcher key**.

**Spaces & Pins** lets you swap the space and tab number shortcuts. The darkening shortcuts require **Darken pages that stay light**. With Find open, `F3` and `Shift+F3` also step through matches. While editing local Markdown, `Ctrl+S` saves the file and `Ctrl+Shift+S` opens Save As.

---

## For developers

### Why the source is here

You can see how Search handles the pages you visit, build a copy with your own changes and check it against the release. The Windows implementation lives in [Sources/Search](https://github.com/amichyrpi/Search/tree/next/Sources/Search), with the C# files beside their upstream counterparts. The [test suite](https://github.com/amichyrpi/Search/tree/next/Tests) follows the same layout.

### Building it

Install the [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) and the [WebView2 Evergreen Runtime](https://developer.microsoft.com/en-us/microsoft-edge/webview2/#download). Open `Search.Windows.sln` in Visual Studio or run these commands from the repository root in PowerShell.

```powershell
dotnet build Search.Windows.sln
dotnet run --project Sources/Search/Search.Windows.csproj -- --data-dir "$PWD\build\windows\dev-profile"
```

The second command opens a separate development profile. Omit the `--data-dir` argument to use the usual Search data folder.

Run `.\build-windows.ps1` to build both architectures in parallel. The first run downloads a pinned Inno Setup compiler from NuGet. The files land in `build\windows\`.

| Processor | Installer | Portable app | Debug symbols |
| --- | --- | --- | --- |
| x64 | `SearchInstall-x64.exe` | `Search-<version>-win-x64.zip` | `Search-<version>-win-x64-PDB.zip` |
| ARM64 | `SearchInstall-arm64.exe` | `Search-<version>-win-arm64.zip` | `Search-<version>-win-arm64-PDB.zip` |

For a portable app, extract the whole ZIP and run `Search.exe`. To build just the portable app and symbols for one processor, choose one command.

```powershell
.\build-windows.ps1 -Runtime win-x64
.\build-windows.ps1 -Runtime win-arm64
```

All builds use the installed runtimes and include the WebView2 loader and API libraries. Search downloads the matching `.update` file for in-app updates. The separate PDB ZIPs serve the same purpose as macOS dSYMs. They let a debugger map a crash back to source lines. Use the symbols from the exact build and processor that produced the crash.

Run `python Tests/check-installer.py` after a full build to check both architectures and match the symbols to the packaged DLLs. Pushes to `next` and other branches provide downloadable artifacts in GitHub Actions. A successful push to `main` publishes `Search <version>` with the tag `v<version>` once per version. Update `VERSION` before the next release. To customize the release notes, add `Installer/v<version>.md` with a bold summary and sections for changes. Otherwise the workflow groups commit titles since the previous stable release.

### How it's put together

- **C# and WPF** draw the window, sidebar, tab strip, settings and panels. `Design.cs` defines the shared colors and controls. `Shortcuts.cs` contains the keyboard defaults.
- **WebView2** hosts pages. Search restores the tab list first and creates web views as you visit tabs. Profiles keep their own website data.
- **Shield** checks requests against blocking rules. **Hide Elements** remembers selectors for each site and reapplies them when a page opens.
- **Extensions** run in WebView2. `Crx.cs` checks the downloaded package before Search unpacks it. You can also load a local extension folder and reload it after edits.
- **Local data** goes through `Store.cs`. `Session.cs` describes windows, spaces and tabs. `PasswordProof.Windows.cs` handles saved Search logins and Windows Hello checks.

### Testing it without closing it

Run the unit tests from PowerShell. Add `-Smoke` for the desktop tests, which open the browser with a separate data folder and serve test pages over loopback. The desktop tests require an interactive Windows session. Debug builds include the test harness. For a Release test build, use `dotnet build Sources/Search/Search.Windows.csproj -c Release -p:IncludeSmokeTests=true`. The installer and portable ZIPs omit the harness and test pages.

```powershell
.\Tests\test-windows.ps1
.\Tests\test-windows.ps1 -Smoke
```

For a small navigation test, enable **Settings › About › Allow local test plans**. Open a plan from **Review plan…** or launch `Search.exe --review-test-plan "W:\test-plans\navigation.json"` with the full path to a local JSON file. Review the steps in Search and approve the run. Search uses a temporary WebView2 profile and two built-in pages. Here’s a plan you can save as `navigation.json`.

```json
{
  "steps": [
    {"op":"open","fixture":"first"},
    {"op":"assertTitle","title":"First test page"},
    {"op":"open","fixture":"second"},
    {"op":"wait","ms":200},
    {"op":"back"},
    {"op":"assertUrl","url":"search-test://fixtures/first"},
    {"op":"forward"},
    {"op":"assertTitle","title":"Second test page"}
  ]
}
```

To use a coding agent, turn on **Settings › About › Let coding agents use Search** and choose **Copy command**. Configure your MCP client to run that command over stdio. Keep a regular Search window visible. Each client gets a separate window and temporary InPrivate profile. Review each destination and the text to share. Choose **Stop Agent** to disconnect one client or press `Ctrl+Alt+Shift+.` to disconnect all clients.

The agent can read a section by heading, scroll by a pixel offset, and wait up to ten seconds for visible text to appear or disappear. A `run` request can group up to 16 steps. Search checks the entire request before starting, keeps approval prompts for each step, and stops on failure.

### Contributing

For a bug report, include your Windows version, processor architecture, WebView2 version and steps to reproduce it. For a change, add a regression test beside the affected feature. Use `python scripts/windows_parity.py --check` to check the coverage tables against their recorded evidence. Report security issues privately through the repository’s Security tab.

### License

The code is available under the [MIT license](LICENSE). Office Commun owns the Search name and app icon. Please rename your fork and use your own icon before distributing it.

The Windows package includes a copy of the [Public Suffix List](https://publicsuffix.org/list/public_suffix_list.dat) under the [Mozilla Public License 2.0](https://mozilla.org/MPL/2.0/).
