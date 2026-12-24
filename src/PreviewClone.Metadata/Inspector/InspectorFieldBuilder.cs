using PreviewClone.Core.Abstractions.Metadata;

namespace PreviewClone.Metadata.Inspector;

/// <summary>Accumulates <see cref="InspectorField"/>s, skipping blank values and duplicate labels within a group.</summary>
internal sealed class InspectorFieldBuilder
{
    private readonly List<InspectorField> _fields = [];
    private readonly HashSet<(string? Group, string Label)> _seen = [];

    /// <summary>Gets the number of fields added so far.</summary>
    public int Count => _fields.Count;

    /// <summary>Adds a read-only field when <paramref name="value"/> is not blank.</summary>
    public InspectorFieldBuilder Add(string label, string? value, string? group = null)
        => Add(label, value, isEditable: false, group);

    /// <summary>Adds a field when <paramref name="value"/> is not blank (or always when editable).</summary>
    public InspectorFieldBuilder Add(string label, string? value, bool isEditable, string? group)
    {
        if ((string.IsNullOrWhiteSpace(value) && !isEditable) || !_seen.Add((group, label)))
        {
            return this;
        }

        _fields.Add(new InspectorField(label, string.IsNullOrWhiteSpace(value) ? null : value.Trim(), isEditable, group));
        return this;
    }

    /// <summary>Adds a field even when a field with the same label exists in the group (list rows).</summary>
    public InspectorFieldBuilder AddRow(string label, string? value, bool isEditable, string? group)
    {
        _fields.Add(new InspectorField(label, value, isEditable, group));
        return this;
    }

    /// <summary>Returns whether a field with the label exists in the group.</summary>
    public bool Contains(string label, string? group = null) => _seen.Contains((group, label));

    /// <summary>Returns the fields in insertion order.</summary>
    public IReadOnlyList<InspectorField> Build() => _fields.ToArray();
}
