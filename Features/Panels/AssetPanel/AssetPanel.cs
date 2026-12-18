namespace SparkyEdit.AssetPanel;

public class AssetPanel : ISingleton<AssetPanel>
{
    public static AssetPanel Instance { get; } = new();
    public static Core Core => Core.Instance;
}
