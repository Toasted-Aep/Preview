using System.Xml;

namespace PreviewClone.QuickLook.Content;

/// <summary>
/// Passes on what another reader reads, and stops when the content is nested too deeply or has too many parts to be kept in memory: a
/// few kilobytes of a packed file can unpack to gigabytes of elements.
/// </summary>
/// <param name="inner">The reader of the content.</param>
/// <param name="deepest">The most elements inside each other.</param>
/// <param name="mostNodes">The most elements, texts and attributes together.</param>
/// <param name="ct">Cancels it.</param>
internal sealed class LimitedXmlReader(XmlReader inner, int deepest, int mostNodes, CancellationToken ct) : XmlReader
{
    private int _nodes;

    /// <inheritdoc />
    public override int AttributeCount => inner.AttributeCount;

    /// <inheritdoc />
    public override string BaseURI => inner.BaseURI;

    /// <inheritdoc />
    public override int Depth => inner.Depth;

    /// <inheritdoc />
    public override bool EOF => inner.EOF;

    /// <inheritdoc />
    public override bool IsEmptyElement => inner.IsEmptyElement;

    /// <inheritdoc />
    public override string LocalName => inner.LocalName;

    /// <inheritdoc />
    public override string NamespaceURI => inner.NamespaceURI;

    /// <inheritdoc />
    public override XmlNameTable NameTable => inner.NameTable;

    /// <inheritdoc />
    public override XmlNodeType NodeType => inner.NodeType;

    /// <inheritdoc />
    public override string Prefix => inner.Prefix;

    /// <inheritdoc />
    public override ReadState ReadState => inner.ReadState;

    /// <inheritdoc />
    public override string Value => inner.Value;

    /// <inheritdoc />
    public override string GetAttribute(int i) => inner.GetAttribute(i);

    /// <inheritdoc />
    public override string? GetAttribute(string name) => inner.GetAttribute(name);

    /// <inheritdoc />
    public override string? GetAttribute(string name, string? namespaceURI) => inner.GetAttribute(name, namespaceURI);

    /// <inheritdoc />
    public override string? LookupNamespace(string prefix) => inner.LookupNamespace(prefix);

    /// <inheritdoc />
    public override bool MoveToAttribute(string name) => inner.MoveToAttribute(name);

    /// <inheritdoc />
    public override bool MoveToAttribute(string name, string? ns) => inner.MoveToAttribute(name, ns);

    /// <inheritdoc />
    public override bool MoveToElement() => inner.MoveToElement();

    /// <inheritdoc />
    public override bool MoveToFirstAttribute() => inner.MoveToFirstAttribute();

    /// <inheritdoc />
    public override bool MoveToNextAttribute() => inner.MoveToNextAttribute();

    /// <inheritdoc />
    public override bool ReadAttributeValue() => inner.ReadAttributeValue();

    /// <inheritdoc />
    public override void ResolveEntity() => inner.ResolveEntity();

    /// <inheritdoc />
    public override bool Read()
    {
        if (!inner.Read())
        {
            return false;
        }

        if ((_nodes & 0xFFF) == 0)
        {
            ct.ThrowIfCancellationRequested();
        }

        _nodes += inner.NodeType == XmlNodeType.EndElement ? 0 : 1 + inner.AttributeCount;
        return inner.Depth > deepest ? throw new InvalidDataException("The content of the file is nested too deeply.")
            : _nodes > mostNodes ? throw new InvalidDataException("The file is too large for a preview.")
            : true;
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
