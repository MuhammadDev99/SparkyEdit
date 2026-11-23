using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetCore = SparkyEdit.AssetPanel.Core;

namespace SparkyEdit.TimelinePanel.Core;

/// <summary>
/// Project assets (see <see cref="ProjectAsset"/>): creating an empty one, linking another project file as one, and reading a linked one again.
/// A project is a <see cref="SequenceAsset"/> as far as the asset panel and the timeline tabs are concerned; what is special about it is how a clip plays it.
/// </summary>
public partial class ClipOperations
{
    /// <summary>Timelines of linked projects replaced by a reload: still registered (timelines cannot be removed), never saved.</summary>
    internal static readonly HashSet<Timeline> RetiredLinkedTimelines = [];

    /// <summary>"Project 1", "Project 2" ... the first name no sequence, project or timeline uses yet.</summary>
    private static string NextProjectName()
    {
        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        foreach (SequenceAsset s in AssetCore.Instance.GetProjectItems().Sequences)
            used.Add(s.Name);
        foreach (Timeline t in TimelineEditor.Timeline.GetAll())
            used.Add(t.Name);

        for (int n = 1; ; n++)
        {
            string name = $"Project {n}";
            if (!used.Contains(name))
                return name;
        }
    }

    /// <summary>A name like <paramref name="wanted"/> that no sequence, project or timeline uses yet ("Name", "Name (2)" ...).</summary>
    private static string UniqueProjectName(string wanted)
    {
        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        foreach (SequenceAsset s in AssetCore.Instance.GetProjectItems().Sequences)
            used.Add(s.Name);
        foreach (Timeline t in TimelineEditor.Timeline.GetAll())
            used.Add(t.Name);

        string name = string.IsNullOrWhiteSpace(wanted) ? "Project" : wanted.Trim();
        if (!used.Contains(name))
            return name;
        for (int n = 2; ; n++)
        {
            string candidate = $"{name} ({n})";
            if (!used.Contains(candidate))
                return candidate;
        }
    }

    /// <summary>
    /// Assets panel, "New Project": an empty project (no clips, no camera: the user builds the scene and adds the camera) with its own timeline. It starts with the
    /// resolution, frame rate and sample rate of the timeline that is open, and can be changed like any timeline's.
    /// </summary>
    public static ProjectAsset CreateProjectAsset()
    {
        using var _ = ChangeTracker.Track(label: "New Project");

        string name = NextProjectName();
        Timeline? basis = TimelineOperations.ActiveTimelineOrNull;
        var inner = new Timeline { Name = name };
        if (basis != null)
        {
            inner.FrameRate = basis.FrameRate;
            inner.Width = basis.Width;
            inner.Height = basis.Height;
            inner.SampleRate = basis.SampleRate;
        }

        var asset = new ProjectAsset { Name = name, Timeline = inner };
        TimelineEditor.Timeline.Add(inner);
        AssetCore.Instance.Add(asset);
        return asset;
    }

    /// <summary>
    /// Assets panel, "Import Project...": another project file played as a project. Its (active) timeline is read from the file now and again whenever the project is opened or
    /// <see cref="ReloadLinkedProject"/> is used; only the path is saved in this file. Null and an <paramref name="error"/> when the file cannot be used.
    /// </summary>
    public static ProjectAsset? ImportLinkedProject(string path, out string? error)
    {
        error = null;
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = "That is not a usable file path.";
            return null;
        }

        var asset = new ProjectAsset { Name = UniqueProjectName(Path.GetFileNameWithoutExtension(full)) };
        List<LoadWarning> warnings = [];
        Timeline? timeline = SparkyMapper.LoadLinkedTimeline(asset, full, null, ProjectContext.Instance.Path, warnings, 0);
        if (timeline == null)
        {
            error = warnings.Count > 0 ? warnings[0].Message : "The project file could not be read.";
            return null;
        }

        // (a linked timeline is NOT added to TimelineEditor.Timeline: it belongs to the other file and is never saved in this one)
        asset.Timeline = timeline;
        timeline.Name = asset.Name;

        using var _ = ChangeTracker.Track(label: "Import Project");
        AssetCore.Instance.Add(asset);
        return asset;
    }

    /// <summary>
    /// Reads the file of a linked project again (it was changed outside): every clip that plays the project shows the new picture and plays the new sound. False and an
    /// <paramref name="error"/> when the project is not linked, its timeline is open in the timeline panel, or the file cannot be read (the old content stays).
    /// </summary>
    public static bool ReloadLinkedProject(ProjectAsset project, out string? error)
    {
        ArgumentNullException.ThrowIfNull(project);
        error = null;
        if (string.IsNullOrEmpty(project.LinkedFile))
        {
            error = "This project is stored in this file; it is not linked to another one.";
            return false;
        }
        if (ReferenceEquals(TimelineOperations.ActiveTimelineOrNull, project.Timeline))
        {
            error = "Close the project's timeline tab first (switch to another timeline), then reload it.";
            return false;
        }

        List<LoadWarning> warnings = [];
        Timeline? fresh = SparkyMapper.LoadLinkedTimeline(project, project.LinkedFile, null, ProjectContext.Instance.Path, warnings, project.Id);
        if (fresh == null)
        {
            error = warnings.Count > 0 ? warnings[0].Message : "The project file could not be read.";
            return false;
        }

        using var _ = ChangeTracker.Track(label: "Reload Linked Project");
        fresh.Name = project.Name;
        RetiredLinkedTimelines.Add(project.Timeline);
        project.Timeline = fresh;
        SparkyEdit.PlaybackPipeline.VideoAndImageDecoding.ProjectTextureCache.Instance.Forget(project.Id);
        return true;
    }
}
