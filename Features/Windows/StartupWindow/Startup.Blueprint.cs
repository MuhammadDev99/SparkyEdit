namespace SparkyEdit.Features;

using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

// ==========================================================================================
// STARTUP WINDOW BLUEPRINT  (Features/StartupWindow/Startup.Blueprint.cs)
//
// The first thing the user sees: a small window to START a project (new) or CONTINUE one (open / recent).
// It only CHOOSES. The editor (MainWindow) is built after the choice, and SaveService does the actual
// opening / creating, so there is still exactly one place that swaps a project in (Save.Service.cs Swap).
//
// This file is the contract only: types, interfaces and the rules the implementation must follow.
// Nothing here runs. Planned implementation files (same split as Settings / SaveService):
//
//   Features/StartupWindow/Startup.Blueprint.cs  this file (DTOs, contracts, rules)
//   Features/StartupWindow/Startup.Launcher.cs   AppLauncher: args, "show startup or not", hand-off to MainWindow
//   Features/StartupWindow/Startup.Window.cs     StartupWindow : IStartupOperations, ISingleton<StartupWindow> (view, built in code)
//   Features/StartupWindow/Startup.Recent.cs     RecentProjectsStore : IRecentProjectsOperations (recent.json)
//   Features/StartupWindow/Startup.Scanner.cs    ProjectScanner : IProjectScanner (finds projects in the projects folder)
//   Features/StartupWindow/Startup.Validate.cs   NewProjectValidator (name + folder -> NewProjectCheck)
//   Features/StartupWindow/Startup.AiModels.cs   StartupAiModelsPage (AI tool install / repair / uninstall cards)
//
// ------------------------------------------------------------------------------------------
// RULES THIS BLUEPRINT RELIES ON
//   1. The startup window never touches the editor engine: no TimelineEditor, no AssetCore, no
//      SaveService.Instance, no Veldrid, no TimelinePanel. It may only use SettingsStore, RecentProjectsStore,
//      SparkyPaths, SparkyIo.PeekHeader, SparkyDialogs, ThemeColors. That keeps it fast to show (the editor is the
//      slow part of startup), and the engine cannot break it.
//   2. It CHOOSES, it never loads or saves a project. Result = StartupChoice. SaveService stays the only owner
//      of open / new / save (rule 4 of the Save blueprint: a bad file never leaves a half-replaced project).
//   3. It must never stop the editor from launching. Any exception on the startup path is logged and the app
//      continues exactly as it does today (plain MainWindow, empty project).
//   4. Recents are bookkeeping, not truth. An entry can point at a file that is gone. This feature never deletes
//      anything from disk: "Remove" only removes the list entry. (Delete / rename project: out of scope.)
//   5. No toasts and no context menu here: NotificationView and ContextMenuView are overlays inside MainWindow, which
//      does not exist yet. Errors are shown inline in the window; row actions are plain buttons.
//   6. Not an edit: no history, no dirty state. At this point nothing is open, so the unsaved-changes guard never fires.
//   7. Same conventions as the rest of the app: built in code (like SettingsWindow), singleton via ISingleton,
//      JSON through Newtonsoft + StringEnumConverter, timestamps as ISO 8601 text, atomic writes (temp + Move),
//      UI thread only for controls, file IO off the UI thread.
// ==========================================================================================


// ------------------------------------------------------------------------------------------
// 1. WHAT THE USER SEES
//
//  Window: ~900 x 560, centered, resizable down to 760 x 480. Own title "SparkyEdit". No menu.
//  Closing it (X / Alt+F4) = quit the app (no editor exists yet).
//
//  HOME page
//  +-----------------------+------------------------------------------------------------+
//  |  SparkyEdit           |  [ Search projects...                                  ]   |
//  |  v0.1.0               |                                                            |
//  |                       |  RECENT                                                    |
//  |  [ + New project ]    |  * My Film            D:\Films\My Film\My Film.sparky      |
//  |  [   Open project... ]|    Edited 2 hours ago                      [pin] [..] [x]  |
//  |                       |  * Wedding            ...                                  |
//  |                       |                                                            |
//  |                       |  IN YOUR PROJECTS FOLDER   (not in the recent list)        |
//  |                       |  * Old Trailer        Documents\SparkyEdit\Old Trailer     |
//  |  [ Settings ]         |                                                            |
//  |                       |  (inline error strip appears here, dismissible)            |
//  +-----------------------+------------------------------------------------------------+
//
//  NEW page (replaces the right side; "Back" or Esc returns to Home)
//  +-----------------------+------------------------------------------------------------+
//  |  (same left column)   |  New project                                               |
//  |                       |  Name        [ Untitled                                 ]  |
//  |                       |  Frame rate  [ 30 fps  v ]                                 |
//  |                       |  Location    [ C:\Users\me\Documents\SparkyEdit  ] [Browse] |
//  |                       |  Will be saved as:                                         |
//  |                       |    C:\...\SparkyEdit\Untitled\Untitled.sparky              |
//  |                       |  (note: 'Untitled' exists, will be saved as 'Untitled (2)')|
//  |                       |                                   [ Back ]  [ Create ]     |
//  +-----------------------+------------------------------------------------------------+
//
//  Row (recent / discovered):  name, full path (dim, trimmed in the middle), "Edited <relative time>" from the
//  file's last-write time, and buttons: Pin, Show in folder, Remove from list. Double click / Enter = open.
//  A MISSING file stays in the list, dimmed, labeled "File not found", only "Remove" and "Show in folder" (parent) work.
//
//  Empty state (no recents, nothing in the projects folder): "No projects yet", with New project emphasized.
// ------------------------------------------------------------------------------------------

public enum StartupPage
{
    Home,
    New,
    Edit,
    AiModels,
}


// ------------------------------------------------------------------------------------------
// 2. RESULT OF THE WINDOW
// ------------------------------------------------------------------------------------------

public enum StartupAction
{
    /// <summary>The user closed the window. The app exits.</summary>
    Quit,
    /// <summary>Make a new project from <see cref="StartupChoice.New"/>.</summary>
    NewProject,
    /// <summary>Open the project at <see cref="StartupChoice.Path"/> (already checked with PeekHeader).</summary>
    OpenProject,
}

/// <summary>What the user wants to start with. Folder is the PARENT (the projects folder or whatever they chose), not the final folder.</summary>
public sealed record NewProjectOptions(
    string Name,
    FrameRate FrameRate,
    string Folder,
    int Width = ProjectResolution.DefaultWidth,
    int Height = ProjectResolution.DefaultHeight,
    int SampleRate = ProjectAudio.DefaultSampleRate);

public sealed record StartupChoice(StartupAction Action, NewProjectOptions? New = null, string? Path = null);


// ------------------------------------------------------------------------------------------
// 3. PUBLIC CONTRACT  (reach it through StartupWindow.Instance, like SettingsWindow.Instance)
// ------------------------------------------------------------------------------------------

public interface IStartupOperations
{
    /// <summary>
    /// Shows the window and completes when the user has decided. Creates the window as the application's MainWindow
    /// (so file pickers and the Settings window get it as their owner, see SparkyDialogs.Owner). The caller
    /// (AppLauncher) swaps in the editor afterwards and closes this window. Never throws for a user mistake: those are shown inline.
    /// <paramref name="notice"/> is shown in the window's message strip right away (e.g. a command-line file that was not found).
    /// </summary>
    Task<StartupChoice> ShowAsync(StartupPage page = StartupPage.Home, string? notice = null);
}

// ---- recent projects ----

/// <summary>One remembered project. Stored as-is in recent.json. Nothing here is read from the project file.</summary>
public sealed record RecentProject
{
    /// <summary>Full path of the .sparky file. The identity of the entry (compared OrdinalIgnoreCase, Windows paths).</summary>
    public string Path { get; init; } = string.Empty;

    /// <summary>Name for display, taken from the file name at the time it was opened / saved.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>ISO 8601 text on purpose (same reason as SparkyFile.SavedAtUtc).</summary>
    public string LastOpenedUtc { get; init; } = string.Empty;

    /// <summary>Pinned entries stay at the top and are never dropped by the size cap.</summary>
    public bool IsPinned { get; init; }
}

public static class RecentLimits
{
    /// <summary>Unpinned entries beyond this are dropped (oldest first). Pinned ones do not count.</summary>
    public const int Max = 30;
}

public interface IRecentProjectsOperations
{
    /// <summary>Pinned first, then by LastOpenedUtc descending. Never null.</summary>
    IReadOnlyList<RecentProject> Items { get; }

    /// <summary>Raised after Items changed. UI thread.</summary>
    event Action? Changed;

    /// <summary>Last frame rate used in the New page, offered as the next default. Factory default Fps30.</summary>
    FrameRate LastFrameRate { get; set; }

    /// <summary>Moves the project to the top (adds it when new) and schedules a save.</summary>
    void Touch(string path);

    /// <summary>Removes the list entry only. The file on disk is untouched.</summary>
    void Remove(string path);

    void SetPinned(string path, bool pinned);

    /// <summary>Reads recent.json. Missing / unreadable file = empty list, not an error (same as SettingsStore.LoadAsync).</summary>
    Task LoadAsync();

    /// <summary>Writes now, blocking. Called when the app closes.</summary>
    void Flush();
}

// ---- projects folder scan ----

/// <summary>A project found by looking inside the projects folder (shown under "In your projects folder").</summary>
public sealed record DiscoveredProject(string Path, string Name, DateTime LastWriteUtc, long SizeBytes);

public interface IProjectScanner
{
    /// <summary>
    /// Finds <c>&lt;root&gt;/&lt;Name&gt;/&lt;Name&gt;.sparky</c> (the folder-per-project convention of SparkyPaths.ResolveSavePath),
    /// ONE level deep, newest first. Does not parse the files. A missing root = empty list. Runs off the UI thread,
    /// honours <paramref name="ct"/> (the window was closed or the folder setting changed), never throws for IO errors.
    /// </summary>
    Task<IReadOnlyList<DiscoveredProject>> ScanAsync(string root, CancellationToken ct);
}

// ---- checks before Create / Open ----

public enum NewProjectProblem
{
    None,
    NameEmpty,         // blank after trimming: Create stays disabled, no message until the user typed something and deleted it
    FolderEmpty,
    FolderInvalid,     // illegal characters / not an absolute path
    FolderNotWritable, // found by the writability probe at Create time (create folder, create + delete a temp file)
}

/// <summary>Live result shown under the form. <see cref="FinalPath"/> is exactly what SaveService will use.</summary>
public sealed record NewProjectCheck(
    NewProjectProblem Problem,
    string? FinalPath = null,   // Folder/Name/Name.sparky after sanitizing and the "(2)" rule; null while Problem != None
    bool WillRename = false,    // the wanted name was taken: FinalPath ends in "Name (2)" ...
    string? Message = null      // user-facing text for the problem
);

/// <summary>Header only, read without parsing the whole file. What the window needs to say "yes, this opens" or a clear no.</summary>
public sealed record ProjectPeek(string Name, string SavedAtUtc, int FormatVersion, string WrittenBy);


// ------------------------------------------------------------------------------------------
// 4. STATES, KEYS
//
//  A list row has a Status (computed off the UI thread, after the first paint, so the window shows at once):
//    Checking    initial, row is shown normally (a hung network path simply stays here, it never blocks the window)
//    Available   file exists
//    Missing     file or its folder does not exist
//    Unreadable  a header check (PeekHeader) said no during this session: damaged, not a project, too new ...
//
//  Keys (the window handles them itself, they are not part of InputDispatcher: that belongs to the editor):
//    Ctrl+N          New page, focus the name box          Esc            back from New page / clear search
//    Ctrl+O          open file picker                      Enter          open selected row / Create on New page
//    Up / Down       move selection in the list            Delete         remove selected row from the list (NOT from disk)
//    Ctrl+F          focus search                          Ctrl+,         Settings (same as the editor)
// ------------------------------------------------------------------------------------------


// ------------------------------------------------------------------------------------------
// 5. ALGORITHMS
//
// LAUNCH  (Startup.Launcher.cs, called from App.OnFrameworkInitializationCompleted)
//   1. Parse desktop.Args: the first argument that ends in ".sparky" and exists is "open this" (double click in Explorer,
//      file association, drag a file onto the exe). That skips the window: go to step 5 with OpenProject.
//   2. Read settings first (SettingsStore.LoadAsync moves here from the MainWindow constructor: the window needs
//      ProjectsFolder and ShowStartupWindow before anything is shown) and RecentProjectsStore.LoadAsync. Both tiny.
//   3. AppSettings.ShowStartupWindow == false -> go to step 5 with no choice (today's behaviour).
//   4. StartupWindow.ShowAsync(). Quit -> desktop.Shutdown(). Otherwise a choice.
//   5. HAND-OFF (see below), then run the choice.
//   Whole thing is wrapped: an exception anywhere before step 5 = log it and continue with no choice (rule 3).
//   OnFrameworkInitializationCompleted is synchronous: the launcher is an async method started there
//   (async void with try / catch, the same shape as MainWindow.Fire).
//
// HAND-OFF  (the one subtle part: Avalonia shuts the app down when the last window closes)
//   a. desktop.MainWindow = startup window while it is open (the lifetime shows it).
//   b. On a choice: close the Settings window if open (SettingsWindow.Instance.Close(); it is owned by the startup window).
//   c. editor = new MainWindow(); desktop.MainWindow = editor; editor.Show();   <- the editor is set and shown FIRST
//   d. startup.Close();                                                         <- only then close the startup window
//   e. Run the choice on the UI thread, awaited:
//        OpenProject -> await SaveService.Instance.OpenAsync(path)
//        NewProject  -> await SaveService.Instance.NewProjectAsync(options)   (new overload, section 6)
//      The project cannot be swapped in earlier: TimelineContext.RebindTimeline is only set once the TimelinePanelControl
//      exists, which happens inside new MainWindow().
//   f. If (e) fails, the editor is already up: the user sees SaveService's error notification and an empty project, and
//      can use Ctrl+O. This is the accepted cost of keeping rule 2 (see Open Decision B).
//
// OPEN  (Home page: double click a row, Enter, or "Open project...")
//   1. "Open project..." -> SparkyDialogs.PickOpenPathAsync(SparkyPaths.ProjectsRoot). Null = stay on the page.
//   2. Background: SparkyIo.PeekHeader(path). Errors come back as SparkyFileError, shown in the inline strip, the window
//      stays open, and the row (if any) is marked unreadable for this session:
//        NotFound / AccessDenied / NotASparkyFile / TooNew ("update SparkyEdit to open this project") / TooOld / Corrupt
//   3. OK -> StartupChoice(OpenProject, Path). Recents are NOT touched here (see TRACKING).
//
// NEW  (New page)
//   1. Name changes -> NewProjectValidator.Check(name, folder) on every keystroke (cheap, no disk write): sanitize with
//      SparkyPaths.SanitizeName, build the path with SparkyPaths.ResolveSavePath, show FinalPath and the "(2)" note.
//      Same two functions SaveAsAsync uses, so the preview is the path that will really be used.
//   2. Create: (a) Directory.CreateDirectory(folder) (b) writability probe: write + delete a temp file in it. Any failure
//      -> FolderNotWritable inline, window stays open. (c) recents.LastFrameRate = chosen. (d) StartupChoice(NewProject).
//      The name is re-resolved by SaveService at save time, so two instances racing for one name cannot overwrite each other.
//   3. The project is written to disk right away (see NewProjectAsync, section 6), not "Untitled, path null, ask on first save":
//      auto save needs a path (AutoSaver skips path-less projects) and the project should show up in the recent list at once.
//
// TRACKING RECENTS  (the window does not do it; one rule for every way a project becomes current)
//   RecentProjectsStore subscribes to ProjectContext.Instance.Changed. When Path changed to a non-null value: Touch(Path)
//   (name = file name without extension). That covers Open (picker, recent, command line), New (after its first save), and
//   Save As. SaveCopyAsync does not change the context, so a copy never appears. Because it is one hook, the in-editor
//   Ctrl+O / Ctrl+S feed the same list. Subscribed in AppLauncher, before the first project is opened.
//
// LIST BUILD  (Home page)
//   1. Immediately: rows from RecentProjectsStore.Items (pinned first). The window is visible with this.
//   2. Background, per row, in parallel with a short timeout: File.Exists + last write time + size -> Status, "Edited ..." text.
//   3. Background: ProjectScanner.ScanAsync(SparkyPaths.ProjectsRoot, ct). Result minus anything already in recents (full
//      path compare) -> section "In your projects folder". Cancelled when the window closes. Re-run when
//      SettingsStore.Changed reports a different ProjectsFolder (the Settings window can be open on top of this one).
//   4. Search box filters both sections by name and path, case-insensitive, as the user types. No debounce needed: lists are small.
//   5. RecentProjectsStore.Changed -> rebuild rows (pin / remove).
//
// WINDOW BEHAVIOUR
//   - Show on the monitor with the mouse / primary, WindowStartupLocation.CenterScreen. No fade-in tricks: it must be up in
//     well under a second, which is why rule 1 forbids touching the engine.
//   - Closing without a choice completes ShowAsync with Quit. The Closed handler detaches events and cancels the scan.
//   - Settings button -> SettingsWindow.Instance.Show() (non-modal, owned by this window, already works with MainWindow).
//   - There is NO "show at startup" switch here any more: it lives only in Settings > General (AppSettings.ShowStartupWindow).
//   - Sorting (Last opened / Last edited / Name / Size, plus reverse) is stored in AppSettings.StartupSort / StartupSortReversed.
//     Pinned recent projects stay on top whatever the sort is.
//   - A busy overlay (spinner + "Opening ...") covers the window from the click until the editor replaces it, and while deleting.
//   - "Delete" deletes the project from the DISK (file, .bak / .tmp / .autosave, and its folder when empty) after a confirmation.
//     The media cache is never touched. A project whose file is already gone is only taken off the list.
// ------------------------------------------------------------------------------------------


// ------------------------------------------------------------------------------------------
// 6. CHANGES MADE TO EXISTING CODE  (all additive, except where noted)
//
//   App.cs                          OnFrameworkInitializationCompleted: instead of "desktop.MainWindow = new MainWindow()" start
//                                   AppLauncher.RunAsync(desktop). (Changed line.)
//   MainWindow.cs                   Remove "_ = SettingsStore.Instance.LoadAsync()" (the launcher does it earlier). AutoSaver.Start()
//                                   and everything else stays. The editor still works standalone if the launcher is bypassed.
//   Save.Service.cs                 + NewProjectAsync(NewProjectOptions options): the guard, then Swap(new project with Timeline.FrameRate =
//                                   options.FrameRate, name = options.Name, path null), release the gate, then SaveToAsync(resolved
//                                   path, makeCurrent: true). (Release first: SaveToAsync takes the same non-reentrant gate.) The existing
//                                   parameterless NewProjectAsync() stays for Ctrl+N inside the editor.
//                                   If the first save fails the project stays open and dirty (existing _forceDirty behaviour) and the
//                                   user is told; nothing else to undo.
//   Save.Paths.cs                   + SparkyPaths.ResolveNewProjectPath(parent, name, out renamed): Parent/Name/Name.sparky for ANY parent folder,
//                                   with the same "(2)" rule as ResolveSavePath. Used by the New page preview and by NewProjectAsync.
//   Save.Io.cs                      + SparkyIo.PeekHeader(path): ProjectPeek. Forward-only JsonTextReader that reads "format",
//                                   "formatVersion", "writtenBy", "savedAtUtc", "project" and STOPS at "assets" (the SparkyFile property
//                                   order puts the header first), so a 200 MB project costs a few KB of reading. Same error codes and
//                                   version checks as Read, so "TooNew" etc. read identically.
//   Save.Dialogs.cs                 + SparkyDialogs.PickFolderAsync(title, startFolder). SettingsWindow.MakeFolderChoice has its own
//                                   folder picker today: move it here and have both call it (optional tidy-up).
//   Settings.Blueprint.cs           + AppSettings.ShowStartupWindow (bool, default true). SettingsPage gets a "General" page that holds the
//                                   switch. (ProjectsFolder already exists and is what this feature reads for Location.)
//   Settings.Window.cs              + the General page.
//   Program.cs                      unchanged: args reach the launcher through desktop.Args.
//   SparkyEdit.csproj               unchanged (SDK globbing picks the new files up).
//
//   NOT changed on purpose: AppSettings does not get a recent-projects list. Settings are "every user setting" and every
//   Update raises Changed, which the timeline re-applies; the recent list changes on every open / save and is not a setting.
//   (This replaces the "recent-files list (AppSettings, later)" remark in the Save blueprint, OPEN algorithm step 2.)
//
// FILES ON DISK
//   %AppData%/SparkyEdit/settings.json   existing
//   %AppData%/SparkyEdit/recent.json     new, written like settings.json (indented, StringEnumConverter, debounced, temp + Move, Flush on exit):
//       { "Version": 1, "LastFrameRate": "Fps30",
//         "Items": [ { "Path": "D:\\Films\\My Film\\My Film.sparky", "Name": "My Film",
//                      "LastOpenedUtc": "2026-10-13T09:31:00.0000000Z", "IsPinned": false } ] }
//   Unknown / newer "version", or any parse failure -> start with an empty list (do not overwrite a file we could not read
//   until the user has changed the list; keep it as recent.json.bak once).
// ------------------------------------------------------------------------------------------


// ------------------------------------------------------------------------------------------
// 7. EDGE CASES  (what the implementation must do, in one place)
//
//   - First run, nothing exists:              empty state; projects folder is NOT created until a project is.
//   - Projects folder setting points nowhere: scan = empty; New page shows the path as "will be created"; Create makes it.
//   - Recent file deleted / drive unplugged:  row dimmed "File not found"; Open is disabled; Remove works; reappears fine on next launch
//                                             if the file is back (the entry is kept, only the status changes).
//   - Same file reached by two paths:         compare full path (Path.GetFullPath, OrdinalIgnoreCase); the first touch wins.
//   - Network / OneDrive path is slow:        status checks have a timeout (rows stay "Checking" then "Missing"), never block the UI.
//   - Name with illegal characters / "CON":   SanitizeName already handles it; the preview shows the sanitized result.
//   - Path too long:                          SanitizeName caps the name; a long parent folder makes the final path invalid ->
//                                             FolderInvalid with a message (checked in Check via Path.GetFullPath try / catch).
//   - Peek says TooNew:                       inline "This project was made with a newer SparkyEdit (x.y). Update to open it."
//   - Two windows from a double click:        v1 has no single-instance handling. A second SparkyEdit.exe is simply a second app.
//   - Command-line path does not exist:       ignore the argument and show the window (with an inline note), never crash.
//   - Window closed while a scan runs:        CancellationToken, results are dropped.
//   - Dark / light, DPI:                      ThemeColors only (Neutral ramp + Primary), no hardcoded colors, same fonts as the editor.
// ------------------------------------------------------------------------------------------


// ------------------------------------------------------------------------------------------
// 8. TESTS  (extend TimelinePanel/Core/Dev/Tests; the logic parts are pure and need no window)
//
//   - Recent store: Touch moves to top / dedupes by full path (case-insensitive); cap drops oldest UNPINNED only;
//     pin survives the cap; Remove never touches disk; corrupt / unknown-version file = empty list; round trip file -> store -> file.
//   - ProjectScanner: finds Root/A/A.sparky, ignores Root/A/B.sparky and files two levels down, missing root = empty, sorted newest first.
//   - NewProjectValidator: empty name, illegal characters, reserved names, taken name -> "(2)" and WillRename, taken "(2)" -> "(3)",
//     non-absolute folder, too-long path.
//   - PeekHeader: valid v1, wrong magic, version too new / too old, truncated before "assets" (Corrupt), a header-only prefix of a
//     real file is enough, giant file reads only a small prefix (assert bytes read).
//   - Launcher: argument parsing (first .sparky wins, missing file ignored, no args), startup exception falls through to a plain editor.
//   - Manual: close startup window = process exits; Create / Open hand-off leaves exactly one window and the app keeps running;
//     Settings window open during hand-off closes with it; a recent whose file was deleted shows dimmed.
// ------------------------------------------------------------------------------------------


// ------------------------------------------------------------------------------------------
// 9. OPEN DECISIONS  (my default is first; each is cheap to change before implementation)
//
//   A. Two windows vs. one: separate lightweight startup window (chosen: fast, rule 1) vs. a full-window overlay inside
//      MainWindow (no hand-off, but the editor and Veldrid must be built before anything is visible, and the editor is
//      visible behind it).
//   B. Open that fails AFTER the hand-off (file passed the header check but the body is corrupt): stay in the editor with
//      SaveService's error notification (chosen) vs. build the editor hidden first, open there, and only show it on
//      success (nicer, but needs a check that TimelinePanelControl / Veldrid can Rebind while the window is not shown).
//   C. Recents: file in %AppData% (chosen) vs. scanning only. Scanning is kept as a second source so a reinstall or a new
//      machine still shows the projects folder, but it cannot know "last opened" or "pinned".
//   D. Getting back here from the editor: v1 has no menu, so no way back except restarting. Cheap follow-up: a "Home" command
//      (Ctrl+Shift+H or a button next to the Settings gear) that runs ConfirmCanDiscardAsync and then shows this window again
//      as the page in front of the editor. Not part of this implementation.
//   E. New page fields: Name, Frame rate, Location only. The project model has no resolution / sample rate / template today;
//      the page gets those fields when the model does (NewProjectOptions then grows, nothing else changes).
//   F. Thumbnails: DONE. Every successful save (throttled to one per 20 s, never while playing / exporting) renders the playhead frame
//      (FrameCapture, the export path) and writes "<Name>.sparky.thumb.png" next to the project (ProjectThumbnail). The row shows it as a
//      208 x 117 picture and falls back to the letter tile when there is none. Delete removes it, Edit (rename) moves it.
//      Row buttons (Pin, Edit, Show in folder, Delete) are stacked vertically at the right edge.
//      Row height: RowMinHeight = 140 px floor (the old row was 115 px, the real height is now about 150); the thumbnail, name (20), path / info (13) and buttons (13) are scaled up to fill it.
//   G. Reopen the last project automatically (a setting): not now; it is one more branch in LAUNCH step 3 when wanted.
//   H. Frame rate default on the New page: the last one used (chosen, stored in recent.json) vs. always 30 fps.
// ------------------------------------------------------------------------------------------
