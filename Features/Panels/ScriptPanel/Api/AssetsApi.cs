namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetCore = global::SparkyEdit.AssetPanel.Core;
using AssetPlacement = global::SparkyEdit.TimelinePanel.Features.AssetPlacement;

/// <summary>
/// The project's asset pool (the asset panel). Import media files, look assets up by name.
/// Text and 3D shapes are made by <c>Sparky.Timeline.AddText</c> / <c>AddShape</c>, which create their asset for you.
/// </summary>
public sealed class AssetsApi
{
    internal AssetsApi() { }

    /// <summary>Every asset in the project.</summary>
    public IReadOnlyList<AssetHandle> All => Ui.Run(() => Pool().Select(a => new AssetHandle(a)).ToList());

    /// <summary>Assets of one kind: "Video", "Audio", "Image", "Text", "Sequence", "Shape" or "Model".</summary>
    public IReadOnlyList<AssetHandle> OfType(string type) =>
        Ui.Run(() => Pool().Where(a => string.Equals(AssetHandle.Kind(a), type, StringComparison.OrdinalIgnoreCase)).Select(a => new AssetHandle(a)).ToList());

    public AssetHandle? Get(int id) => Ui.Run(() => Pool().FirstOrDefault(a => a.Id == id) is { } a ? new AssetHandle(a) : null);

    /// <summary>
    /// Finds an asset by name: an exact match (ignoring case) wins, otherwise the only asset whose name contains the text.
    /// Returns null when nothing matches; throws when several do (use a longer name, or <c>OfType</c>).
    /// </summary>
    public AssetHandle? Find(string name)
    {
        return Ui.Run(() =>
        {
            var all = Pool();
            Asset? exact = all.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
                return new AssetHandle(exact);

            var partial = all.Where(a => a.Name.Contains(name ?? string.Empty, StringComparison.OrdinalIgnoreCase)).ToList();
            if (partial.Count == 1)
                return new AssetHandle(partial[0]);
            if (partial.Count > 1)
                throw new ArgumentException($"'{name}' matches {partial.Count} assets: {string.Join(", ", partial.Select(a => "\"" + a.Name + "\""))}. Use a longer name.");
            return null;
        });
    }

    /// <summary>
    /// Imports a video, audio, image or glTF model file into the project and waits until it is ready (this can take a few seconds for long videos).
    /// A file that is already in the project is not imported twice: the existing asset is returned.
    /// </summary>
    public AssetHandle Import(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Give the path of a media file.", nameof(path));

        string full = Path.GetFullPath(path);
        if (!File.Exists(full))
            throw new FileNotFoundException($"The file '{full}' does not exist.");
        if (!AssetCore.IsSupported(full))
            throw new ArgumentException($"'{Path.GetFileName(full)}' is not a supported media type (video, audio, image or glTF model).");

        Asset? existing = Ui.Run(() => Pool().FirstOrDefault(a => a.SourcePath.Length > 0 && string.Equals(Path.GetFullPath(a.SourcePath), full, StringComparison.OrdinalIgnoreCase)));
        if (existing != null)
            return new AssetHandle(existing);

        AssetsResult result = Ui.Await(() => AssetCore.Instance.LoadMediaAsync([full]));

        Asset? made = (Asset?)result.Customs.FirstOrDefault() ?? (Asset?)result.Videos.FirstOrDefault() ?? (Asset?)result.Audios.FirstOrDefault() ?? (Asset?)result.Images.FirstOrDefault() ?? result.Models.FirstOrDefault();
        if (made == null)
            throw new InvalidOperationException($"'{Path.GetFileName(full)}' could not be imported.");

        bool broken = made switch
        {
            VideoAsset v => v.Metadata == null,
            AudioAsset a => a.Metadata == null,
            ImageAsset i => i.Metadata == null,
            _ => false,
        };
        if (broken)
            throw new InvalidOperationException($"'{Path.GetFileName(full)}' could not be read (damaged file, or a format the editor does not support).");

        return new AssetHandle(made);
    }

    /// <summary>Imports several files, in order.</summary>
    public IReadOnlyList<AssetHandle> Import(params string[] paths) => paths.Select(Import).ToList();

    /// <summary>Removes an asset from the project. Refused while a clip on the timeline still plays it.</summary>
    public void Remove(AssetHandle asset)
    {
        if (asset == null)
            throw new ArgumentNullException(nameof(asset));
        Ui.Run(() =>
        {
            if (AssetPlacement.IsInUse(asset.Asset))
                throw new InvalidOperationException($"'{asset.Name}' is used by a clip on the timeline. Delete those clips first.");
            AssetCore.Instance.Delete([asset.Asset]);
        });
    }

    internal static List<Asset> Pool()
    {
        AssetsResult r = AssetCore.Instance.GetProjectItems();
        var all = new List<Asset>();
        all.AddRange(r.Videos);
        all.AddRange(r.Audios);
        all.AddRange(r.Images);
        all.AddRange(r.Sequences);
        all.AddRange(r.Primitives);
        all.AddRange(r.Texts);
        all.AddRange(r.Adjustments);
        all.AddRange(r.Models);
        all.AddRange(r.Customs);
        return all;
    }
}
