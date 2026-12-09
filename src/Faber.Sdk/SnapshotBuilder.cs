using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Faber.Sdk;

/// <summary>Builds a single observation rooted at the printer entity.</summary>
public sealed class SnapshotBuilder
{
    private readonly string observedAt;
    private readonly Dictionary<string, Node> entities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SectionResult> sections = new(StringComparer.Ordinal);
    private readonly List<PrinterRelation> relations = [];

    /// <summary>Starts an observation with a timestamp in round-trip (O) format.</summary>
    public SnapshotBuilder(string observedAt)
    {
        this.observedAt = observedAt;
        Root = CreateNode("printer");
    }

    /// <summary>The root entity, with ID printer.</summary>
    public Node Root { get; }

    /// <summary>Looks up an entity added to this observation by exact ID.</summary>
    public Node GetEntity(string id) => entities[id];

    /// <summary>Records complete, partial, or unsupported coverage for a requested section.</summary>
    public void SetCoverage(string section, string coverage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(section);
        if (coverage is not ("complete" or "partial" or "unsupported"))
            throw new ArgumentException($"未知的查询范围状态：{coverage}", nameof(coverage));

        sections[section] = new SectionResult(section, coverage);
    }

    /// <summary>Copies the current entities, sections, and relations into a standalone observation.</summary>
    public PrinterObservation Build() => new(
        observedAt,
        sections.Values.ToArray(),
        entities.Values.Select(node => node.Build()).ToArray(),
        relations.ToArray());

    private Node CreateNode(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var node = new Node(this, id);
        if (!entities.TryAdd(id, node))
            throw new InvalidOperationException($"实体 ID 重复：{id}");

        return node;
    }

    /// <summary>An entity being constructed within one observation.</summary>
    public sealed class Node
    {
        private readonly SnapshotBuilder owner;
        private readonly Dictionary<string, PrinterComponent> components = new(StringComparer.Ordinal);

        internal Node(SnapshotBuilder owner, string id)
        {
            this.owner = owner;
            Id = id;
        }

        /// <summary>The stable identifier of the entity.</summary>
        public string Id { get; }

        /// <summary>Creates a new entity linked to this one with a contains relation.</summary>
        public Node AddChild(string id)
        {
            var child = owner.CreateNode(id);
            ConnectTo(child, "contains");
            return child;
        }

        /// <summary>Adds a uniquely typed component using source-generated JSON metadata.</summary>
        public void Add<T>(string type, int version, T value, JsonTypeInfo<T> jsonType)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(type);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version);
            var payload = JsonSerializer.SerializeToElement(value, jsonType);
            if (payload.ValueKind != JsonValueKind.Object)
                throw new ArgumentException($"组件 {type} 的载荷必须是 JSON 对象。", nameof(value));
            if (!components.TryAdd(type, new PrinterComponent(type, version, payload.GetRawText())))
                throw new InvalidOperationException($"实体 {Id} 已具有组件 {type}。");
        }

        /// <summary>Adds a directed relation to another entity in the same observation.</summary>
        public void ConnectTo(Node target, string kind)
        {
            ArgumentNullException.ThrowIfNull(target);
            ArgumentException.ThrowIfNullOrWhiteSpace(kind);
            if (!ReferenceEquals(owner, target.owner))
                throw new InvalidOperationException("关系的两端必须属于同一份快照。");

            owner.relations.Add(new PrinterRelation(Id, kind, target.Id));
        }

        internal PrinterEntity Build() => new(Id, components.Values.ToArray());
    }
}
