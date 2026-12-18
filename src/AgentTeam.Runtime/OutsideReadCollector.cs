using AgentTeam.Tools;

namespace AgentTeam.Runtime;

/// <summary>收集工具执行期间发生的越界读取，由循环落为事件后清空。</summary>
internal sealed class OutsideReadCollector : IOutsideReadSink
{
    private readonly List<OutsideReadRecord> _records = [];

    public void Record(OutsideReadRecord record)
    {
        lock (_records)
        {
            _records.Add(record);
        }
    }

    public IReadOnlyList<OutsideReadRecord> Drain()
    {
        lock (_records)
        {
            if (_records.Count == 0)
            {
                return Array.Empty<OutsideReadRecord>();
            }

            var copy = _records.ToArray();
            _records.Clear();
            return copy;
        }
    }
}
