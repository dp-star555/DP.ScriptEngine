namespace ScriptEngine.Compilation;

/// <summary>容量有限的线程安全缓存，超出时移除最久没用的；移除一项时它的顺序记录也一起移除。</summary>
internal sealed class BoundedCache<T> where T : class
{
    private readonly object _gate = new();
    private readonly int _capacity;
    private readonly Dictionary<string, LinkedListNode<KeyValuePair<string, T>>> _items;
    private readonly LinkedList<KeyValuePair<string, T>> _order = new();

    public BoundedCache(int capacity, StringComparer? comparer = null)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
        _items = new Dictionary<string, LinkedListNode<KeyValuePair<string, T>>>(comparer ?? StringComparer.Ordinal);
    }

    public int Count
    {
        get { lock (_gate) return _items.Count; }
    }

    public int Capacity => _capacity;

    /// <summary>当前全部项；不影响移除的先后。</summary>
    public IReadOnlyList<KeyValuePair<string, T>> ToArray()
    {
        lock (_gate) return _order.ToArray();
    }

    /// <summary>取一项；没有时返回 null。</summary>
    public T? Get(string key)
    {
        lock (_gate) return Touch(key);
    }

    /// <summary>取得已有的，或加入新建的。</summary>
    /// <param name="key">缓存键。</param>
    /// <param name="create">新建一项；在锁内调用，不能耗时。</param>
    /// <param name="removed">因超出容量被移除的项。</param>
    public T GetOrAdd(string key, Func<T> create, out IReadOnlyList<T> removed)
    {
        lock (_gate)
        {
            removed = Array.Empty<T>();
            if (Touch(key) is { } existing) return existing;
            var created = create();
            _items[key] = _order.AddLast(new KeyValuePair<string, T>(key, created));
            if (_items.Count > _capacity) removed = Trim();
            return created;
        }
    }

    /// <summary>加入一项，已有时替换。</summary>
    public void Set(string key, T value)
    {
        lock (_gate)
        {
            if (_items.TryGetValue(key, out var node)) _order.Remove(node);
            _items[key] = _order.AddLast(new KeyValuePair<string, T>(key, value));
            Trim();
        }
    }

    /// <summary>移除并返回一项；没有时返回 null。</summary>
    public T? Remove(string key)
    {
        lock (_gate)
        {
            if (!_items.TryGetValue(key, out var node)) return null;
            _items.Remove(key);
            _order.Remove(node);
            return node.Value.Value;
        }
    }

    /// <summary>清空并返回原有的全部项。</summary>
    public IReadOnlyList<T> Clear()
    {
        lock (_gate)
        {
            var values = _order.Select(item => item.Value).ToArray();
            _items.Clear();
            _order.Clear();
            return values;
        }
    }

    private T? Touch(string key)
    {
        if (!_items.TryGetValue(key, out var node)) return null;
        if (node.Next is not null)
        {
            _order.Remove(node);
            _order.AddLast(node);
        }
        return node.Value.Value;
    }

    private List<T> Trim()
    {
        var removed = new List<T>();
        while (_items.Count > _capacity)
        {
            var oldest = _order.First!;
            _order.RemoveFirst();
            _items.Remove(oldest.Value.Key);
            removed.Add(oldest.Value.Value);
        }
        return removed;
    }
}
