using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;

namespace SparkyEdit.TimelinePanel;

// Clip Commands
public interface IClipCommands
{
    // Generic
    void SelectAll();
    void Deselect();

    // Clipboard
    void Copy();
    void Cut();
    void Paste();
    bool CanPasteAttributes(); // a clip is on the clipboard
    void PasteAttributes(); // gives the selected clips the effects, on/off switches and colour of the copied clip
    bool CanRemoveAttributes(); // at least one selected unlocked clip has an effect or non-default look attribute
    void RemoveAttributes(); // opens the Remove Attributes dialog and clears the chosen attributes from the selected clips

    // Navigation
    void GoToNext();
    void GoToPrevious();
    void GoToFirst();
    void GoToLast();

    // Deletion
    void Delete();
    void RippleDelete();

    // Moves the selected clips (and the clips linked to them) up / down, keeping their position in time.
    // overwrite = false: jumps over tracks where the clips would not fit, to the nearest track with free space (buzz if none).
    // overwrite = true: moves exactly one track and overwrites whatever is there.
    // Returns false when no whole clip is selected (nothing was done), so the key can fall back to navigation.
    bool MoveUp(bool overwrite = false);
    bool MoveDown(bool overwrite = false);

    // Edit & Trimming
    void SplitAtPlayhead();
    void RippleTrimPrevious();
    void RippleTrimNext();

    // Grouping & Linking
    void ToggleLink();
    void ToggleGroup();

    // Stacks the selected clips on top of each other; clips that are already stacked are laid next to each other
    void ToggleStack();
    void Nest();
    void UnNest();

    // Saves a copy of the selected clips (cuts, effects ...) as a new sequence in the assets panel; the timeline is left untouched
    void SaveToAssets();

    // Gives the selected sequence clips their own copy of a sequence they share with other clips
    void MakeSequenceUnique();
    bool CanMakeSequenceUnique();

    // Opens a dialog to rename the sequences of the selected sequence clips (asset name, timeline name and tab title change together)
    void RenameSequences();

    // Opens a dialog to adjust resolution and frame rate for the selected sequence clips' timelines
    void SequenceSettings();

    // Properties & Modifiers
    void ToggleEnabled();
    void ToggleViewLock(); // Lock / unlock the selected clips against being picked in the viewers (Viewport and Scene Viewer)
    void ToggleFx();
    void SetColor(LabelColor color);
    void SetSpeed(double speed, bool isReversed = false);

    // Opens the clip options window for the selected clips; OK applies colour / enabled / effects as one undo step
    void Customize();

    // Management
    void Relink();
}

// Transition Commands
public interface ITransitionCommands
{
    // Selection
    void SelectAll();
    void Deselect();

    // Application
    void ApplyDefault();
    void Apply(Asset asset);

    // Deletion
    void Delete();

    // Navigation
    void GoToNext();
    void GoToPrevious();
    void GoToFirst();
    void GoToLast();
}

// Marker Commands
public interface IMarkerCommands
{
    // Creation
    void Add(); // Drops marker at playhead ('M' key)

    // Selection
    void SelectAll();
    void Deselect();

    // Clipboard
    void Copy();
    void Cut();
    void Paste();

    // Navigation
    void GoToNext();
    void GoToPrevious();
    void GoToFirst();
    void GoToLast();

    // Deletion
    void Delete();
    void Clear(); // Clears all markers

    // Properties & Modifiers
    void SetColor(LabelColor color);
    void SetName(string name);

    // Opens the marker options window for the selected markers; OK applies Name / Color as one undo step
    void Customize();
}

// Track Commands
public interface ITrackCommands
{
    // Management
    void Clear();

    // Targeted Track Toggles (applies to active/targeted tracks)
    void ToggleEnabled(); // Enable / disable the track (disabled = dimmed, not rendered, not heard)
    void ToggleLocked(); // Lock / Unlock editing
    void ToggleTargeted(); // Target / Untarget for patching & edits
    void ToggleSyncLocked(); // Sync Lock (ripple protection)

    // Global Toggles (applies to all tracks simultaneously)
    void ToggleAllEnabled();
    void ToggleAllLocked();
    void ToggleAllTargeted();
    void ToggleAllSyncLocked();

    void CloseGaps(); // Closes gaps for one track using context menu
}

// Timeline Commands
public interface ITimelineCommands
{
    // Transport & Playback
    void TogglePlayPause();
    void StepForward(int frames = 1);
    void StepBackward(int frames = 1);
    void GoToStart(); // Frame 0 (Home key)
    void GoToEnd(); // Last clip frame (End key)
    void SetPlayhead(int frame);

    // In / Out Points (Work Area)
    void MarkIn(); // 'I'
    void MarkOut(); // 'O'
    void MarkSelection(); // 'X' (Marks In/Out around selected clips)
    void ClearIn();
    void ClearOut();
    void ClearInOut(); // Alt + X

    // 3-Point & Sequence Editing
    void Insert(); // ',' (Insert edit at playhead)
    void Overwrite(); // '.' (Overwrite edit at playhead)
    void Lift(); // ';' (Excise work area, leaves gap)
    void Extract(); // ''' (Excise work area, ripple closes)

    // Gaps
    void CloseGaps(); // clears selected gaps
    void CloseAllGaps();

    // Cuts
    void DeleteCuts(); // joins the clips on both sides of the selected cuts again (uncuts them)

    // Tools & Snapping
    void ToggleSnapping();
    void ToggleSelectionFollowsPlayhead();
    void ToggleSelectType(); // 'T': marquee mode: clips -> clip edges -> gaps -> cuts
    void SetTool(TimelineTool tool);

    // View & Zoom
    void ZoomIn(); // 'A' / Ctrl + +
    void ZoomOut(); // 'D' / Ctrl + -
    void ZoomToFit(); // '\' / Shift + Z

    // History
    void Undo(); // Ctrl + Z
    void Redo(); // Ctrl + Shift + Z

    // Settings
    void SequenceSettings();

    // Viewport Navigation
    void ScrollHorizontal(float pixelDelta);
    void ScrollVertical(float pixelDelta);
    void ZoomBy(float factor, float? anchorLocalX = null);
    void SetZoom(float targetZoom, float? anchorLocalX = null);
}
