# Developing Repo'N'Launcher

WPF on .NET 8. Requires the .NET 8 SDK on Windows.

## Build and run

```powershell
dotnet run --project src\RepoNLauncher
```

Debug builds keep their settings in `%APPDATA%\RepoNLauncher-Dev` instead of `%APPDATA%\RepoNLauncher`, so running from source never touches the installed app's settings.

### Ready-made virtual Bluetooth devices

The **Virtual Bluetooth devices** window starts empty. To have a device of your own ready to add in it, one that answers by itself and explains its bytes in the log, add a class deriving from `BleSample` (`Services\VirtualBle\BleSample.cs`) to `src\RepoNLauncher\LocalSamples`. Each device in the window then has a button to set it up as yours. Git ignores that folder and only debug builds compile it, so it's never pushed or released, and it isn't backed up by git either.

To build the single-file exe (`publish\RepoNLauncher.exe`), add a desktop shortcut and start it:

```powershell
.\publish.ps1                         # closes a running copy first
.\publish.ps1 -NoShortcut -NoLaunch
```

That exe doesn't update itself; the installed app does.

## Installers and updates

[Velopack](https://velopack.io) builds the installers into `release\out`:

- `RepoNLauncher-win-Setup.exe`: installs for the current user, no admin needed.
- `RepoNLauncher-win.msi`: install wizard, for the current user or everyone on the PC.
- `RepoNLauncher-win-Portable.zip`: runs without installing.
- The packages and `releases.win.json` that installed copies update from.

Both installers add only a Start menu icon, since neither can offer a choice. The installed app asks on its first start whether to add a desktop icon (`Services\DesktopIcon.cs`), once per Windows user. Velopack updates that icon with its own and removes it on uninstall.

The app checks the repo's GitHub releases when it starts and every 4 hours (`Services\UpdateService.cs`). Checking needs the releases to be public: while the repo is private, the status bar says it couldn't check.

Velopack updates by renaming the install's `current` folder, and gives up if any program holds it open, then starts the old version again without saying so. A program's working folder counts, so `Program.Main` moves the app's out of `current` before it starts anything: IDEs, the emulator and consoles opened from the app would otherwise inherit it. When the updater does fail, the old version notices (it was restarted with a newer package still waiting) and says so.

**Uninstall…** in the status bar (`Services\Uninstaller.cs`) hands over to a PowerShell script once the app has closed. The script runs the installer's own uninstall (msiexec for the .msi, `Update.exe uninstall` for the Setup.exe; for the portable zip it deletes only the zip's files). If that works, it deletes the app's settings, caches, temp files and Velopack log.

`vpk` is pinned in `.config\dotnet-tools.json`, and `release.ps1` restores it.

## Making a release

1. Raise `<Version>` in `src\RepoNLauncher\RepoNLauncher.csproj`. Installed copies only update to a higher version.
2. Build the installers into `release\out`:

   ```powershell
   .\release.ps1
   ```

3. Publish them as a GitHub release tagged `v<version>`, which installed copies then update to. This needs the GitHub CLI signed in (`gh auth login`):

   ```powershell
   .\release.ps1 -Publish
   ```

   It first asks for the release's description, which GitHub shows on the release page. Type it in markdown, a line at a time, and end it with an empty line. Pressing Enter straight away publishes it without one. To skip the question, give it with `-Notes`:

   ```powershell
   .\release.ps1 -Publish -Notes "Fixed the phone screen going black after a rotate."
   ```

4. The **Readme version** workflow (`.github\workflows\readme-version.yml`) then puts the new version on the readme's download links and commits that to `main`. Pull before your next push. It can also be run by hand from the repo's Actions tab.

### Raising the version with the script

`-Bump` raises the version, commits just that as "Version x.y.z" and pushes it. With `-Publish` it then releases it, so this one command does steps 1 to 3:

```powershell
.\release.ps1 -Bump ask -Publish
```

| `-Bump` | New version, from 1.0.0 |
| --- | --- |
| `patch` | 1.0.1 |
| `minor` | 1.1.0 |
| `major` | 2.0.0 |
| `1.2.0` | the version given |
| `ask` | asks "New version [1.0.1]:" and takes what you type, or the suggestion on Enter |

- The new version must be higher than the current one, since installed copies only update to a higher version. `ask` asks again until it is.
- With `-Publish` it also asks for the description, right after the version and before committing anything, so the build then runs without stopping. `-Notes` works here too.
- It stops before changing anything if there are uncommitted changes, if you're not on `main`, or if GitHub has commits you haven't pulled, so the release always matches what's on GitHub.
- It works as a saved start command in the dashboard's Run tab: `powershell -NoProfile -File release.ps1 -Bump ask -Publish`. Answer the questions in the box under the console.
- If the release fails after the version was pushed, run `.\release.ps1 -Publish` to try again.

To try an update before publishing, set `REPONLAUNCHER_UPDATE_FEED` to a folder of releases (such as `release\out`) before starting the installed app. It then updates from there instead of GitHub.

The installers aren't signed, so Windows SmartScreen warns before the first install. `vpk pack` can sign them with `--signParams` or `--azureTrustedSignFile`.
