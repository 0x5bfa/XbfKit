using XbfKit.Schema;

namespace XbfKit.Compilation.GenXbf;

/// <summary>Describes an app or library XAML type supplied to the compiler.</summary>
public interface IGenXbfTypeInfo
{
    /// <summary>Gets the fully qualified type name.</summary>
    string FullName { get; }

    /// <summary>Gets the base type, or <see langword="null"/>.</summary>
    IGenXbfTypeInfo? BaseType { get; }

    /// <summary>Gets the name of the content property declared on this type itself, or <see langword="null"/>.</summary>
    string? ContentPropertyName { get; }

    /// <summary>Gets whether the type is a collection.</summary>
    bool IsCollection { get; }

    /// <summary>Gets whether the type is a dictionary.</summary>
    bool IsDictionary { get; }

    /// <summary>Gets a member by name, or <see langword="null"/> when it is unknown.</summary>
    /// <param name="name">The simple XAML member name.</param>
    IGenXbfMemberInfo? GetMember(string name);
}

/// <summary>Describes a member of an <see cref="IGenXbfTypeInfo"/>.</summary>
public interface IGenXbfMemberInfo
{
    /// <summary>Gets the member name.</summary>
    string Name { get; }

    /// <summary>Gets the full name of the member value type, or <see langword="null"/> when it is unknown.</summary>
    string? TypeFullName { get; }

    /// <summary>Gets the full name of the declaring type, or <see langword="null"/> to use the type that supplied the member.</summary>
    string? DeclaringTypeFullName { get; }
}

/// <summary>Resolves non-framework XAML types by full name.</summary>
public interface IGenXbfMetadataProvider
{
    /// <summary>Gets a type by full name, or <see langword="null"/> when it is unknown.</summary>
    /// <param name="fullName">The fully qualified runtime type name.</param>
    IGenXbfTypeInfo? GetType(string fullName);
}

internal sealed class XType
{
    public ushort Id;
    public required string Name;
    public required string FullName;
    public int XmlnsIndex = -1;
    public IGenXbfTypeInfo? Info;
    public XType? Base;

    public bool IsCustom => Id == 0;

    public override string ToString() => IsCustom ? FullName : $"T{Id}:{Name}";
}

internal sealed class XProp
{
    public ushort Id;
    public required string Name;
    public required XType Declaring;
    public XType? Type;

    public bool IsCustom => Id == 0;

    public override string ToString() => IsCustom ? $"{Declaring.Name}.{Name}" : $"P{Id}:{Name}";
}

/// <summary>Merges the trusted WUX schema with app metadata, the way GenXbf sees types.</summary>
internal sealed class GenXbfTypeSystem
{
    internal const string PresentationNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    internal const string XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    internal const ushort TObject = 8, TTypeName = 10, TBoolean = 36, TBrush = 37, TColor = 42, TCornerRadius = 46,
        TDpProxy = 50, TDouble = 52, TGridLength = 65, TInt32 = 76, TLength = 80, TString = 113, TStyle = 114,
        TThickness = 124, TVisualState = 137, TVisualStateGroup = 138, TControlTemplate = 191, TDataTemplate = 194,
        TKeyTime = 228, TSetter = 263, TResourceDictionary = 371, TStoryboard = 393, TTemplateBinding = 272,
        TBinding = 564, TVisualTransition = 140;

    internal const ushort PSetterValue = 475, PSetterProperty = 474, PSetterTarget = 1562, PStyleTargetType = 247,
        PStyleBasedOn = 244, PTemplate = 117, PVisualStateGroups = 326;

    private static readonly Dictionary<string, string> ContentProperties = new(StringComparer.Ordinal)
    {
        ["Windows.UI.Xaml.Controls.Panel"] = "Children",
        ["Windows.UI.Xaml.Controls.Border"] = "Child",
        ["Windows.UI.Xaml.Controls.Viewbox"] = "Child",
        ["Windows.UI.Xaml.Controls.Primitives.Popup"] = "Child",
        ["Windows.UI.Xaml.Controls.ContentControl"] = "Content",
        ["Windows.UI.Xaml.Controls.UserControl"] = "Content",
        ["Windows.UI.Xaml.Controls.ContentPresenter"] = "Content",
        ["Windows.UI.Xaml.Controls.TextBlock"] = "Inlines",
        ["Windows.UI.Xaml.Controls.RichTextBlock"] = "Blocks",
        ["Windows.UI.Xaml.Documents.Span"] = "Inlines",
        ["Windows.UI.Xaml.Documents.Paragraph"] = "Inlines",
        ["Windows.UI.Xaml.Documents.Run"] = "Text",
        ["Windows.UI.Xaml.Controls.ItemsControl"] = "Items",
        ["Windows.UI.Xaml.Style"] = "Setters",
        ["Windows.UI.Xaml.Setter"] = "Value",
        ["Windows.UI.Xaml.VisualState"] = "Storyboard",
        ["Windows.UI.Xaml.VisualTransition"] = "Storyboard",
        ["Windows.UI.Xaml.VisualStateGroup"] = "States",
        ["Windows.UI.Xaml.Media.Animation.Storyboard"] = "Children",
        ["Windows.UI.Xaml.Media.Animation.DoubleAnimationUsingKeyFrames"] = "KeyFrames",
        ["Windows.UI.Xaml.Media.Animation.ColorAnimationUsingKeyFrames"] = "KeyFrames",
        ["Windows.UI.Xaml.Media.Animation.ObjectAnimationUsingKeyFrames"] = "KeyFrames",
        ["Windows.UI.Xaml.Media.GradientBrush"] = "GradientStops",
        ["Windows.UI.Xaml.Media.TransformGroup"] = "Children",
        ["Windows.UI.Xaml.FrameworkTemplate"] = "Template",
        ["Windows.UI.Xaml.Controls.Page"] = "Content",
        ["Windows.UI.Xaml.Controls.Primitives.FlyoutBase"] = "Content",
        ["Windows.UI.Xaml.Controls.Flyout"] = "Content",
        ["Windows.UI.Xaml.Controls.PathIcon"] = "Data",
    };

    private readonly XbfTrustedSchema _schema;
    private readonly IGenXbfMetadataProvider? _provider;
    private readonly Dictionary<ushort, XType> _trusted = [];
    private readonly Dictionary<string, XType> _custom = new(StringComparer.Ordinal);
    private readonly Dictionary<(XType, string), XProp?> _props = [];

    public GenXbfTypeSystem(XbfTrustedSchema schema, IGenXbfMetadataProvider? provider)
    {
        _schema = schema;
        _provider = provider;
    }

    public XbfTrustedSchema Schema => _schema;

    public IReadOnlyList<string> XmlNamespaces { get; set; } = [];

    public XType Trusted(ushort id)
    {
        if (_trusted.TryGetValue(id, out XType? t))
        {
            return t;
        }

        XbfTrustedType tt = _schema.GetType(id) ?? throw new InvalidOperationException($"Unknown trusted type {id}.");
        t = new XType { Id = id, Name = tt.Name, FullName = tt.FullName };
        _trusted[id] = t;
        if (tt.BaseTypeId != 0 && tt.BaseTypeId != id)
        {
            t.Base = Trusted(tt.BaseTypeId);
        }

        return t;
    }

    public XType ResolveElement(string ns, string local)
    {
        return TryResolveElement(ns, local) ?? throw new GenXbfException($"Unknown XAML type {{{ns}}}{local}.");
    }

    public XType? TryResolveElement(string ns, string local)
    {
        if (ns == PresentationNs)
        {
            foreach (ushort id in _schema.GetTypeIdsByName(local))
            {
                XbfTrustedType tt = _schema.GetType(id)!.Value;
                if (tt.FullName.StartsWith("Windows.UI.Xaml.", StringComparison.Ordinal) || tt.FullName.StartsWith("Windows.UI.Text.", StringComparison.Ordinal))
                {
                    return Trusted(id);
                }
            }

            return null;
        }

        if (ns == XamlNs)
        {
            return local switch
            {
                "Double" => Trusted(TDouble),
                "Int32" => Trusted(TInt32),
                "String" => Trusted(TString),
                "Boolean" => Trusted(TBoolean),
                "Object" => Trusted(TObject),
                _ => null,
            };
        }

        if (ns.StartsWith("using:", StringComparison.Ordinal))
        {
            string fullName = ns["using:".Length..] + "." + local;
            return ResolveFullName(fullName, ns);
        }

        return null;
    }

    public XType? ResolveFullName(string fullName, string? xmlns = null)
    {
        if (_custom.TryGetValue(fullName, out XType? c))
        {
            return c;
        }

        if (fullName.StartsWith("Windows.", StringComparison.Ordinal) && _schema.TryGetTypeIdByFullName(fullName, out ushort tid))
        {
            return Trusted(tid);
        }

        switch (fullName)
        {
            // The markup compiler names WinRT fundamental types without a namespace ("String", "Boolean", ...).
            case "System.String" or "String": return Trusted(TString);
            case "System.Object" or "Object": return Trusted(TObject);
            case "System.Double" or "Double": return Trusted(TDouble);
            case "System.Int32" or "Int32": return Trusted(TInt32);
            case "System.Boolean" or "Boolean": return Trusted(TBoolean);
        }

        IGenXbfTypeInfo? info = _provider?.GetType(fullName);
        if (info is null)
        {
            return null;
        }

        int dot = fullName.LastIndexOf('.');
        xmlns ??= "using:" + (dot > 0 ? fullName[..dot] : "");
        c = new XType
        {
            Name = dot >= 0 ? fullName[(dot + 1)..] : fullName,
            FullName = fullName,
            Info = info,
            XmlnsIndex = IndexOfXmlns(xmlns),
        };
        _custom[fullName] = c;
        if (info.BaseType is { } b)
        {
            c.Base = ResolveFullName(b.FullName);
        }

        return c;
    }

    private int IndexOfXmlns(string xmlns)
    {
        for (int i = 0; i < XmlNamespaces.Count; i++)
        {
            if (XmlNamespaces[i] == xmlns)
            {
                return i;
            }
        }

        return -1;
    }

    public XType? TrustedAncestor(XType t)
    {
        for (XType? c = t; c is not null; c = c.Base)
        {
            if (!c.IsCustom)
            {
                return c;
            }
        }

        return null;
    }

    public XProp? ResolveProperty(XType owner, string name)
    {
        if (_props.TryGetValue((owner, name), out XProp? cached))
        {
            return cached;
        }

        XProp? result = null;
        XType? trusted = TrustedAncestor(owner);
        if (trusted is not null && _schema.TryGetPropertyIdOnType(trusted.Id, name, out ushort pid))
        {
            result = TrustedProp(pid);
        }
        else
        {
            for (XType? c = owner; c is not null && c.IsCustom && result is null; c = c.Base)
            {
                IGenXbfMemberInfo? m = c.Info!.GetMember(name);
                if (m is null)
                {
                    continue;
                }

                XType declaring = (m.DeclaringTypeFullName is { } d ? ResolveFullName(d) : null) ?? c;
                result = new XProp
                {
                    Name = name,
                    Declaring = declaring,
                    Type = m.TypeFullName is { } tn ? ResolveFullName(tn) : null,
                };
            }
        }

        _props[(owner, name)] = result;
        return result;
    }

    public XProp TrustedProp(ushort id)
    {
        XbfTrustedProperty tp = _schema.GetProperty(id)!.Value;
        return new XProp
        {
            Id = id,
            Name = tp.Name,
            Declaring = Trusted(tp.DeclaringTypeId),
            Type = tp.PropertyTypeId != 0 ? Trusted(tp.PropertyTypeId) : null,
        };
    }

    public bool IsAssignable(XType from, XType to)
    {
        if (!to.IsCustom && to.Id == TObject)
        {
            return true;
        }

        for (XType? c = from; c is not null; c = c.Base)
        {
            if (ReferenceEquals(c, to) || (!c.IsCustom && !to.IsCustom && c.Id == to.Id))
            {
                return true;
            }
        }

        return false;
    }

    public bool IsCollectionOrDictionary(XType t)
    {
        for (XType? c = t; c is not null; c = c.Base)
        {
            if (c.IsCustom)
            {
                if (c.Info!.IsCollection || c.Info.IsDictionary)
                {
                    return true;
                }
            }
            else if ((_schema.GetType(c.Id)!.Value.Flags & (XbfTrustedTypeFlags.IsCollection | XbfTrustedTypeFlags.IsDictionary)) != 0)
            {
                return true;
            }
        }

        return false;
    }

    public bool IsDictionary(XType t)
    {
        for (XType? c = t; c is not null; c = c.Base)
        {
            if (c.IsCustom ? c.Info!.IsDictionary : (_schema.GetType(c.Id)!.Value.Flags & XbfTrustedTypeFlags.IsDictionary) != 0)
            {
                return true;
            }
        }

        return false;
    }

    public bool DerivesFrom(XType t, ushort id)
    {
        for (XType? c = t; c is not null; c = c.Base)
        {
            if (!c.IsCustom && c.Id == id)
            {
                return true;
            }
        }

        return false;
    }

    public XProp? ContentProperty(XType t)
    {
        for (XType? c = t; c is not null; c = c.Base)
        {
            if (c.IsCustom)
            {
                if (c.Info!.ContentPropertyName is { } cp)
                {
                    return ResolveProperty(t, cp);
                }
            }
            else if (ContentProperties.TryGetValue(c.FullName, out string? name))
            {
                return ResolveProperty(t, name);
            }
        }

        return null;
    }
}

/// <summary>Reports XAML that the GenXbf-compatible compiler cannot translate.</summary>
public sealed class GenXbfException : Exception
{
    internal GenXbfException(string message) : base(message)
    {
    }
}
