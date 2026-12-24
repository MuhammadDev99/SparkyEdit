namespace SparkyEdit.AssetPanel;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

public interface ICoreOperations
{
    Task<AssetsResult> LoadMediaAsync(
        IReadOnlyList<string> filePaths,
        Action<AssetsProgressUpdate>? onProgress = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Makes the cache files of assets already in the project again (project open, cache gone). See <see cref="Core.RegenerateAsync"/>.</summary>
    Task<int> RegenerateAsync(
        IReadOnlyList<Asset> assets,
        Action<AssetsProgressUpdate>? onProgress = null,
        CancellationToken cancellationToken = default
    );

    void Delete(IReadOnlyList<Asset> assets);

    /// <summary>Adds an asset that needs no import (a sequence) to the pool; the asset panel shows it as a ready card.</summary>
    void Add(Asset asset);

    AssetsResult GetProjectItems();

    /// <summary>Replaces the whole pool (project open). See <see cref="Core.ReplaceAll"/>.</summary>
    void ReplaceAll(IReadOnlyList<Asset> assets, IReadOnlyDictionary<int, string>? failed = null);
}

public class AssetsResult
{
    public IReadOnlyList<VideoAsset> Videos { get; init; } = [];
    public IReadOnlyList<AudioAsset> Audios { get; init; } = [];
    public IReadOnlyList<ImageAsset> Images { get; init; } = [];
    public IReadOnlyList<SequenceAsset> Sequences { get; init; } = [];
    public IReadOnlyList<PrimitiveAsset> Primitives { get; init; } = [];
    public IReadOnlyList<TextAsset> Texts { get; init; } = [];
    public IReadOnlyList<AdjustmentAsset> Adjustments { get; init; } = [];
    public IReadOnlyList<CustomAsset> Customs { get; init; } = [];
    public IReadOnlyList<ModelAsset> Models { get; init; } = [];
    public IReadOnlyList<SharedTransformAsset> SharedTransforms { get; init; } = [];
    public IReadOnlyList<MaterialAsset> Materials { get; init; } = [];
    public IReadOnlyList<TemplateAsset> Templates { get; init; } = [];
}
