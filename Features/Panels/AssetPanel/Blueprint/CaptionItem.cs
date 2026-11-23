namespace SparkyEdit.AssetPanel;

using SparkyEdit.TranscribePanel;
using System.IO;

/// <summary>
/// A saved SRT (the captions of one transcribed audio file; every clip cut from the file reads its captions from it) as an entry of the asset panel, same idea as <see cref="TrackItemAsset"/> and <see cref="RotoItemAsset"/>:
/// cards, selection, sorting and search work on <see cref="Asset"/>s. It is only a view of the transcript files in the project's Transcripts folder
/// (the <c>.srt</c> and its <c>.transcript.json</c>), which stay the one place the captions live: it is never in the media pool and never placed as a clip.
/// Double clicking it opens the caption editor in the Transcribe tab.
/// </summary>
public sealed class CaptionItemAsset : Asset
{
    /// <summary>Offset that keeps the ids of caption cards apart from the ids of track and roto cards (all negative).</summary>
    public const int IdBase = 1_500_000_000;

    internal CaptionItemAsset(StoredTranscript transcript, int number)
    {
        Number = number;
        Id = CardId(number);
        JsonPath = transcript.JsonPath ?? string.Empty;
        SourcePath = transcript.SrtPath ?? string.Empty;
        ClipId = transcript.ClipId;
        Name = Path.GetFileNameWithoutExtension(transcript.ClipName) + ".srt";
        CueCount = TranscriptStore.CuesForEditing(transcript).Count;
        IsEdited = TranscriptStore.IsEdited(transcript);
        DurationSec = transcript.Fps > 0 && transcript.DurationFrames > 0 ? transcript.DurationFrames / transcript.Fps : transcript.DurationSec;
    }

    public static int CardId(int number) => -(IdBase + number);

    public override AssetType Type => AssetType.Caption;

    /// <summary>Running number of the transcript file in this session (makes the card id).</summary>
    public int Number { get; }

    /// <summary>The <c>.transcript.json</c> that belongs to the SRT (what the caption editor opens).</summary>
    public string JsonPath { get; }

    /// <summary>The timeline clip it was made for (0 = a timeline range).</summary>
    public int ClipId { get; }

    public int CueCount { get; }
    public bool IsEdited { get; }
    public double DurationSec { get; }

    /// <summary>Changes when the card has to look different (renamed clip, edited captions, ...): the panel then makes the card again.</summary>
    public string Signature => $"{Name}|{CueCount}|{IsEdited}|{DurationSec:0.###}|{SourcePath}";

    public string Describe()
    {
        return $"{Name}  (Captions)\n{CueCount} caption{(CueCount == 1 ? string.Empty : "s")}{(IsEdited ? ", edited" : string.Empty)}\n{SourcePath}\n\nDouble-click to edit, add or delete captions. Edits apply to every clip cut from this audio. Use \"Reveal in Explorer\" to open the .srt file's folder.";
    }
}
