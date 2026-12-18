namespace SparkyEdit;

public interface ISingleton<TSelf> where TSelf : ISingleton<TSelf>
{
    static abstract TSelf Instance { get; }
}