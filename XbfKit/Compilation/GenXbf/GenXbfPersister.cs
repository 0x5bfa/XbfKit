using System.Security.Cryptography;
using System.Text;
using XbfKit.IO;

namespace XbfKit.Compilation.GenXbf;

/// <summary>A string constant whose table id (or inline form) is chosen when persisted.</summary>
internal sealed record GStr(string Value);

/// <summary>One GenXbf object-writer node, before ids are assigned.</summary>
internal sealed class GNode
{
    public required Xbf2Opcode Op;
    public XType? Type;
    public XProp? Prop;
    public XProp? Prop2;
    public Xbf2Constant? Const;
    public string? Text;
    public int Xmlns = -1;
    public GNodeList? Sub;
    public List<string>? StaticResources;
    public List<string>? ThemeResources;
    public Func<GenXbfPersister, Xbf2CustomRuntimeData>? RuntimeData;
    public int Offset = -1;

    public override string ToString() => $"{Op} {Type} {Prop} {Const}";
}

/// <summary>The nodes of one substream, in the order they are written.</summary>
internal sealed class GNodeList
{
    public required int Index;
    public List<GNode> Nodes { get; } = [];

    public GNode Add(GNode n)
    {
        Nodes.Add(n);
        return n;
    }
}

/// <summary>Assigns metadata ids in GenXbf persist order and writes XBF 2.1 substreams.</summary>
internal sealed class GenXbfPersister
{
    private readonly XbfMetadata _metadata = new();
    private readonly Dictionary<string, int> _strings = new(StringComparer.Ordinal);
    private readonly Dictionary<XType, int> _types = [];
    private readonly Dictionary<(XType, string), int> _props = [];
    private readonly SortedDictionary<int, Xbf2Substream> _substreams = [];
    private readonly IReadOnlyList<string> _xmlns;

    public GenXbfPersister(IReadOnlyList<string> xmlns)
    {
        _xmlns = xmlns;
    }

    public XbfDocument Persist(GNodeList root, byte[] hash)
    {
        PersistList(root);
        var nodes = new Xbf2NodeData();
        int expected = 0;
        foreach ((int index, Xbf2Substream s) in _substreams)
        {
            if (index != expected++)
            {
                throw new InvalidOperationException($"Substream {expected - 1} was never persisted.");
            }

            nodes.Substreams.Add(s);
        }

        return new XbfDocument { Version = XbfVersion.Version2_1, Metadata = _metadata, Hash = hash, Nodes = nodes };
    }

    /// <summary>Computes the header checksum: the SHA-256 of the source file with CRLF line endings, as hex text.</summary>
    public static byte[] HashSource(byte[] source)
    {
        // GenXbf hashes the source file as checked out on Windows (CRLF line endings).
        var normalized = new List<byte>(source.Length + source.Length / 20);
        for (int i = 0; i < source.Length; i++)
        {
            if (source[i] == (byte)'\n' && (i == 0 || source[i - 1] != (byte)'\r'))
            {
                normalized.Add((byte)'\r');
            }

            normalized.Add(source[i]);
        }

        byte[] digest = SHA256.HashData(normalized.ToArray());
        return Encoding.ASCII.GetBytes(Convert.ToHexString(digest));
    }

    public ushort Str(string s)
    {
        if (!_strings.TryGetValue(s, out int id))
        {
            id = _metadata.Strings.Count;
            _metadata.Strings.Add(s);
            _strings[s] = id;
        }

        return checked((ushort)id);
    }

    public Xbf2Reference StrRef(string s) => new(Str(s), false);

    public Xbf2Reference TypeRef(XType t)
    {
        if (!t.IsCustom)
        {
            return new Xbf2Reference(t.Id, true);
        }

        if (!_types.TryGetValue(t, out int id))
        {
            if (t.XmlnsIndex < 0)
            {
                throw new GenXbfException($"Type {t.FullName} is not in a declared XML namespace.");
            }

            ushort name = Str(t.Name);
            id = _metadata.Types.Count;
            _metadata.Types.Add(new XbfTypeEntry(XbfTypeFlags.IsUnknown, (uint)t.XmlnsIndex, name));
            _types[t] = id;
        }

        return new Xbf2Reference((ushort)id, false);
    }

    public Xbf2Reference PropRef(XProp p)
    {
        if (!p.IsCustom)
        {
            return new Xbf2Reference(p.Id, true);
        }

        if (!_props.TryGetValue((p.Declaring, p.Name), out int id))
        {
            Xbf2Reference declaring = TypeRef(p.Declaring);
            ushort name = Str(p.Name);
            id = _metadata.Properties.Count;
            _metadata.Properties.Add(new XbfPropertyEntry(XbfPropertyFlags.IsUnknown, declaring.ObjectId, name));
            _props[(p.Declaring, p.Name)] = id;
        }

        return new Xbf2Reference((ushort)id, false);
    }

    public Xbf2Constant Const(Xbf2Constant c)
    {
        if (c.Data is GStr g)
        {
            string s = g.Value;
            bool unique = s.Length > 64 || (s.Length > 2 && (char.IsAsciiDigit(s[0]) || char.IsAsciiDigit(s[1]) || char.IsAsciiDigit(s[2])));
            return unique
                ? new Xbf2Constant(Xbf2ConstantType.UniqueString, s)
                : new Xbf2Constant(Xbf2ConstantType.SharedString, StrRef(s));
        }

        return c;
    }

    private void PersistList(GNodeList list)
    {
        // Nested substreams are persisted first, so their node offsets are final when the runtime data refers to them.
        var instructions = new List<Xbf2Instruction>(list.Nodes.Count);
        int offset = 0;
        foreach (GNode n in list.Nodes)
        {
            if (n.Sub is not null)
            {
                PersistList(n.Sub);
            }

            n.Offset = offset;
            Xbf2Instruction ins = Build(n, offset);
            instructions.Add(ins);
            offset += Xbf2InstructionEncoder.EncodeInstructions([ins]).Length;
        }

        var decoded = new Xbf2DecodedSubstream { NodeLength = offset };
        decoded.Instructions.AddRange(instructions);
        _substreams[list.Index] = Xbf2Substream.Encode(decoded);
    }

    private Xbf2Instruction Build(GNode n, int offset)
    {
        Xbf2Reference? type = null, prop = null, prop2 = null;
        Xbf2Constant? constant = null;
        Xbf2Segment? segment = null;
        switch (n.Op)
        {
            case Xbf2Opcode.PushScopeAddNamespace:
            case Xbf2Opcode.AddNamespace:
                prop2 = new Xbf2Reference(EnsureXmlns(n.Xmlns), false);
                break;
            case Xbf2Opcode.SetValueTypeConvertedResolvedType:
                prop = PropRef(n.Prop!);
                type = TypeRef(n.Type!);
                break;
            case Xbf2Opcode.SetValueTypeConvertedResolvedProperty:
            case Xbf2Opcode.SetValueFromTemplateBinding:
                prop = PropRef(n.Prop!);
                prop2 = PropRef(n.Prop2!);
                break;
            case Xbf2Opcode.SetDeferredProperty:
            case Xbf2Opcode.SetCustomRuntimeData:
                if (n.Prop is not null)
                {
                    prop = PropRef(n.Prop);
                }

                segment = BuildSegment(n);
                break;
            default:
                if (n.Type is not null)
                {
                    type = TypeRef(n.Type);
                }

                if (n.Prop is not null)
                {
                    prop = PropRef(n.Prop);
                }

                break;
        }

        if (n.Const is { } c)
        {
            constant = Const(c);
        }

        return new Xbf2Instruction
        {
            Opcode = n.Op,
            Offset = offset,
            TypeReference = type,
            PropertyReference = prop,
            SecondaryReference = prop2,
            Constant = constant,
            Text = n.Text,
            Segment = segment,
        };
    }

    private Xbf2Segment BuildSegment(GNode n)
    {
        // The order of the StrRef calls sets the string table order: static resources, theme resources, runtime data.
        List<Xbf2Reference> staticResources = [.. (n.StaticResources ?? []).Select(StrRef)];
        List<Xbf2Reference> themeResources = [.. (n.ThemeResources ?? []).Select(StrRef)];
        var segment = new Xbf2Segment
        {
            TargetSubstream = (uint)n.Sub!.Index,
            RuntimeData = n.RuntimeData?.Invoke(this),
        };
        segment.StaticResources.AddRange(staticResources);
        segment.ThemeResources.AddRange(themeResources);
        return segment;
    }

    private ushort EnsureXmlns(int index)
    {
        while (_metadata.XmlNamespaces.Count <= index)
        {
            _metadata.XmlNamespaces.Add(Str(_xmlns[_metadata.XmlNamespaces.Count]));
        }

        return (ushort)index;
    }
}
