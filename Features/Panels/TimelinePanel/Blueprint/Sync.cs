using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel;

public interface IUISyncable<in T>
{
    void Add(IReadOnlyList<T> items);
    void Remove(IReadOnlyList<T> items);
    void Refresh(IReadOnlyList<T> items);
}