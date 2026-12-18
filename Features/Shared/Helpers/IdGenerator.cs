namespace SparkyEdit;

using System.Threading;

public static class IdGenerator<TScope>
{
    private static int _nextId = 0;

    public static int Next() => Interlocked.Increment(ref _nextId);

    public static int Track(int id)
    {
        int current;
        do
        {
            current = Volatile.Read(ref _nextId);
            if (current >= id) break;
        }
        while (Interlocked.CompareExchange(ref _nextId, id, current) != current);

        return id;
    }

    public static void Reset(int startAt = 0) => Interlocked.Exchange(ref _nextId, startAt);
}