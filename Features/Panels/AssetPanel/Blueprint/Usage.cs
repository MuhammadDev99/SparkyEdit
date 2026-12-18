namespace SparkyEdit.AssetPanel;

using System.Collections.Generic;

/// <summary>Where assets are used: how many clips play them and the names of the timelines / sequences those clips sit in (nested ones included).</summary>
public sealed record AssetUsageInfo(int ClipCount, IReadOnlyList<string> TimelineNames);
