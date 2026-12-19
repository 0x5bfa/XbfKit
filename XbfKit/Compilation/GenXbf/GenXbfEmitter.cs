using System.Globalization;
using System.Xml.Linq;
using XbfKit.Xaml;

namespace XbfKit.Compilation.GenXbf;

/// <summary>Turns XAML into optimized GenXbf node lists (the output of GenXbf's ObjectWriter and custom writers).</summary>
internal sealed class GenXbfEmitter
{
    private readonly GenXbfTypeSystem _ts;
    private readonly List<(string Prefix, string Ns)> _decls = [];
    private int _nextSub = 1;
    private XElement _root = null!;
    private readonly List<GNode> _rootContext = [];

    public GenXbfEmitter(GenXbfTypeSystem ts)
    {
        _ts = ts;
    }

    public IReadOnlyList<string> XmlNamespaces => _decls.Select(d => d.Ns).ToList();

    private sealed class Ctx
    {
        // Static and theme resource keys used inside the enclosing template.
        public List<string>? Sr;
        public List<string>? Tr;
        public XType? TemplateTarget;
        public VsmCtx? Vsm;
        public bool InVsmSetters;
        public Ctx? OuterTemplate;

        public Ctx Child() => new() { Sr = Sr, Tr = Tr, TemplateTarget = TemplateTarget, Vsm = Vsm, OuterTemplate = OuterTemplate };

        public void AddSr(string key)
        {
            for (Ctx? c = this; c is not null; c = c.OuterTemplate)
            {
                AddDistinct(c.Sr, key);
            }
        }

        public void AddTr(string key)
        {
            for (Ctx? c = this; c is not null; c = c.OuterTemplate)
            {
                AddDistinct(c.Tr, key);
            }
        }

        private static void AddDistinct(List<string>? list, string value)
        {
            if (list is not null && !list.Contains(value))
            {
                list.Add(value);
            }
        }
    }

    private sealed class VsmCtx
    {
        public readonly List<VsmGroup> Groups = [];
        public readonly List<VsmState> States = [];
        public readonly List<string> Names = [];
        public readonly List<VsmTransition> Transitions = [];
        public bool UnexpectedTokens;
        public VsmGroup? Group;
        public VsmState? State;
    }

    private sealed class VsmTransition
    {
        public string? To;
        public string? From;
        public required GNode Self;
    }

    private sealed class VsmGroup
    {
        public string? Name;
        public bool HasDynamicTimelines;
        public required GNode Self;
    }

    private sealed class VsmState
    {
        public string? Name;
        public int Group;
        public GNode? Storyboard;
        public readonly List<GNode> Setters = [];
    }

    public GNodeList Emit(XDocument doc)
    {
        _root = doc.Root ?? throw new GenXbfException("The XAML document has no root element.");
        foreach (XAttribute a in _root.Attributes())
        {
            if (a.IsNamespaceDeclaration)
            {
                _decls.Add((a.Name.Namespace == XNamespace.None ? "" : a.Name.LocalName, a.Value));
            }
        }

        _ts.XmlNamespaces = XmlNamespaces;
        var main = new GNodeList { Index = 0 };
        for (int i = 0; i < _decls.Count; i++)
        {
            _rootContext.Add(main.Add(new GNode { Op = i == 0 ? Xbf2Opcode.PushScopeAddNamespace : Xbf2Opcode.AddNamespace, Xmlns = i, Text = _decls[i].Prefix }));
        }

        EmitObject(_root, main, new Ctx(), isRoot: true);
        return main;
    }

    private GNodeList NewSub() => new() { Index = _nextSub++ };

    private XType TypeOf(XElement e) => _ts.ResolveElement(e.Name.NamespaceName, e.Name.LocalName);

    private static bool IsPropertyElement(XElement e) => e.Name.LocalName.Contains('.');

    private static string? Directive(XElement e, string name) => e.Attribute(XName.Get(name, GenXbfTypeSystem.XamlNs))?.Value;

    private static string? TextContent(XElement e)
    {
        string text = string.Concat(e.Nodes().OfType<XText>().Select(t => t.Value)).Trim();
        if (text.Length == 0)
        {
            return null;
        }

        return e.Elements().Any()
            ? throw new GenXbfException($"Text mixed with child elements in {e.Name.LocalName} is not supported.")
            : text;
    }

    private GNode EmitObject(XElement e, GNodeList l, Ctx ctx, bool isRoot = false)
    {
        XType t = TypeOf(e);
        int start = l.Nodes.Count;

        if (TextContent(e) is { } text)
        {
            Xbf2Constant? c = TryConvert(t, text, out bool keep);
            GNode n = l.Add(new GNode
            {
                Op = c is null || keep ? Xbf2Opcode.PushScopeCreateTypeWithTypeConvertedConstantBeginInit : Xbf2Opcode.PushScopeCreateTypeWithConstantBeginInit,
                Type = t,
                Const = c ?? Str(text),
            });
            EmitAttributes(e, t, l, ctx);
            l.Add(new GNode { Op = Xbf2Opcode.EndInitPopScope });
            return n;
        }

        GNode open = l.Add(new GNode { Op = isRoot ? Xbf2Opcode.CreateTypeBeginInit : Xbf2Opcode.PushScopeCreateTypeBeginInit, Type = t });
        Ctx inner = ctx.Child();
        if (ctx.Vsm is { } vsm)
        {
            if (_ts.DerivesFrom(t, GenXbfTypeSystem.TVisualStateGroup))
            {
                vsm.Group = new VsmGroup { Self = open, Name = Directive(e, "Name") };
                vsm.Groups.Add(vsm.Group);
            }
            else if (_ts.DerivesFrom(t, GenXbfTypeSystem.TVisualTransition))
            {
                vsm.Transitions.Add(new VsmTransition { Self = open, To = e.Attribute("To")?.Value, From = e.Attribute("From")?.Value });
                if (vsm.Group is { } g)
                {
                    g.HasDynamicTimelines = true;
                }
            }
            else if (_ts.DerivesFrom(t, GenXbfTypeSystem.TVisualState))
            {
                vsm.State = new VsmState { Name = Directive(e, "Name"), Group = vsm.Groups.Count - 1 };
                vsm.States.Add(vsm.State);
            }
            else if (_ts.DerivesFrom(t, GenXbfTypeSystem.TSetter) && ctx.InVsmSetters)
            {
                vsm.State?.Setters.Add(open);
            }
            else if (_ts.DerivesFrom(t, GenXbfTypeSystem.TStoryboard) && vsm.State is { Storyboard: null } st && e.Parent is { } p && (p.Name.LocalName is "VisualState.Storyboard" || TypeOfOrNull(p) is { } pt && _ts.DerivesFrom(pt, GenXbfTypeSystem.TVisualState)))
            {
                st.Storyboard = open;
            }
        }

        if (_ts.DerivesFrom(t, GenXbfTypeSystem.TStyle))
        {
            EmitStyleBody(e, t, l, inner);
        }
        else if (_ts.DerivesFrom(t, GenXbfTypeSystem.TResourceDictionary) && ContentChildren(e).Any())
        {
            EmitExplicitDictionaryBody(e, t, l, inner, isRoot, open);
        }
        else if (_ts.DerivesFrom(t, GenXbfTypeSystem.TFrameworkTemplate))
        {
            EmitTemplateBody(e, t, l, inner);
        }
        else
        {
            EmitBody(e, t, l, inner);
        }

        l.Add(new GNode { Op = Xbf2Opcode.EndInitPopScope });
        return l.Nodes[start];
    }

    private XType? TypeOfOrNull(XElement e) => IsPropertyElement(e) ? null : _ts.TryResolveElement(e.Name.NamespaceName, e.Name.LocalName);

    private static IEnumerable<XElement> ContentChildren(XElement e) => e.Elements().Where(c => !IsPropertyElement(c));

    private static int Bucket(XAttribute a)
    {
        if (a.Name.NamespaceName == GenXbfTypeSystem.XamlNs)
        {
            return a.Name.LocalName switch
            {
                "DeferLoadStrategy" => 1,
                "Load" => 2,
                "Uid" => 3,
                _ => 5,
            };
        }

        return 9;
    }

    private void EmitAttributes(XElement e, XType t, GNodeList l, Ctx ctx, Func<XAttribute, bool>? custom = null)
    {
        foreach (XAttribute a in e.Attributes().Where(a => !a.IsNamespaceDeclaration).OrderBy(Bucket))
        {
            if (custom is not null && custom(a))
            {
                continue;
            }

            if (ctx.Vsm is { } vsmCtx && !IsExpectedVsmMember(t, a))
            {
                // GenXbf's VisualStateGroupCollection writer flags members it does not model (e.g. x:ConnectionId).
                vsmCtx.UnexpectedTokens = true;
            }

            if (a.Name.NamespaceName == GenXbfTypeSystem.XamlNs)
            {
                switch (a.Name.LocalName)
                {
                    case "ConnectionId":
                        l.Add(new GNode { Op = Xbf2Opcode.SetConnectionId, Const = new Xbf2Constant(Xbf2ConstantType.Signed, int.Parse(a.Value, CultureInfo.InvariantCulture)) });
                        break;
                    case "Name":
                        l.Add(new GNode { Op = Xbf2Opcode.SetName, Const = Str(a.Value) });
                        ctx.Vsm?.Names.Add(a.Value);
                        break;
                    case "Class":
                    {
                        var check = new GNode { Op = Xbf2Opcode.CheckPeerType, Text = a.Value };
                        if (l.Nodes.Count > 0 && l.Nodes[^1].Op == Xbf2Opcode.CreateTypeBeginInit)
                        {
                            // GenXbf's node optimizer hoists CheckPeerType above the root object creation when adjacent.
                            l.Nodes.Insert(l.Nodes.Count - 1, check);
                            _rootContext.Add(check);
                        }
                        else
                        {
                            l.Add(check);
                        }

                        break;
                    }

                    case "Key":
                    case "FieldModifier":
                    case "ClassModifier":
                        break;
                    default:
                        throw new GenXbfException($"Unsupported directive x:{a.Name.LocalName}.");
                }

                continue;
            }

            if (a.Name.NamespaceName.Length > 0 && a.Name.NamespaceName != GenXbfTypeSystem.PresentationNs && !a.Name.LocalName.Contains('.'))
            {
                if (a.Name.NamespaceName == "http://schemas.openxmlformats.org/markup-compatibility/2006")
                {
                    continue;
                }

                throw new GenXbfException($"Unsupported attribute {a.Name}.");
            }

            XProp p = ResolveAttributeProperty(e, t, a);
            EmitPropertyText(t, p, a.Value, l, ctx);
        }
    }

    private bool IsExpectedVsmMember(XType t, XAttribute a)
    {
        bool isXaml = a.Name.NamespaceName == GenXbfTypeSystem.XamlNs;
        if (_ts.DerivesFrom(t, GenXbfTypeSystem.TVisualStateGroup) || _ts.DerivesFrom(t, GenXbfTypeSystem.TVisualState))
        {
            return (isXaml && a.Name.LocalName == "Name") || (!isXaml && a.Name.LocalName == "Name");
        }

        if (_ts.DerivesFrom(t, GenXbfTypeSystem.TVisualTransition))
        {
            return !isXaml && a.Name.LocalName is "To" or "From" or "GeneratedDuration" or "GeneratedEasingFunction";
        }

        return true;
    }

    private XProp ResolveAttributeProperty(XElement e, XType t, XAttribute a)
    {
        string name = a.Name.LocalName;
        int dot = name.IndexOf('.');
        if (dot > 0)
        {
            string ns = a.Name.NamespaceName.Length > 0 ? a.Name.NamespaceName : e.GetDefaultNamespace().NamespaceName;
            XType owner = _ts.ResolveElement(ns, name[..dot]);
            return _ts.ResolveProperty(owner, name[(dot + 1)..]) ?? throw new GenXbfException($"Unknown attached property {name}.");
        }

        return _ts.ResolveProperty(t, name) ?? throw new GenXbfException($"Unknown property {t.FullName}.{name}.");
    }

    private void EmitBody(XElement e, XType t, GNodeList l, Ctx ctx)
    {
        EmitAttributes(e, t, l, ctx);
        EmitMembers(e, t, l, ctx);
    }

    private void EmitMembers(XElement e, XType t, GNodeList l, Ctx ctx, Func<XElement, bool>? skip = null)
    {
        bool contentDone = false;
        foreach (XElement c in e.Elements())
        {
            if (skip is not null && skip(c))
            {
                continue;
            }

            if (IsPropertyElement(c))
            {
                string local = c.Name.LocalName;
                int dot = local.IndexOf('.');
                XType owner = _ts.ResolveElement(c.Name.NamespaceName, local[..dot]);
                XProp p = _ts.ResolveProperty(owner, local[(dot + 1)..]) ?? throw new GenXbfException($"Unknown property element {local}.");
                EmitMember(t, p, c.Elements().ToList(), TextContent(c), l, ctx);
                continue;
            }

            if (contentDone)
            {
                continue;
            }

            contentDone = true;
            XProp cp = _ts.ContentProperty(t) ?? throw new GenXbfException($"Type {t.FullName} has no content property.");
            EmitMember(t, cp, ContentChildren(e).Where(x => skip is null || !skip(x)).ToList(), null, l, ctx);
        }
    }

    private void EmitMember(XType owner, XProp p, List<XElement> values, string? text, GNodeList l, Ctx ctx)
    {
        if (values.Count == 0)
        {
            if (text is not null)
            {
                EmitPropertyText(owner, p, text, l, ctx);
            }

            return;
        }

        if (!p.IsCustom && p.Id == GenXbfTypeSystem.PVisualStateGroups)
        {
            EmitVisualStateGroups(p, values, l, ctx);
            return;
        }

        XType? pt = p.Type;
        XType first = TypeOf(values[0]);
        if (pt is not null && _ts.DerivesFrom(pt, GenXbfTypeSystem.TResourceDictionary) && values.Count > 1)
        {
            EmitImplicitDictionary(p, values, l, ctx);
            return;
        }

        Ctx inner = ctx;
        if (!p.IsCustom && p.Id == GenXbfTypeSystem.PVisualStateSetters && ctx.Vsm is not null)
        {
            inner = ctx.Child();
            inner.InVsmSetters = true;
        }

        if (values.Count == 1 && (pt is null || _ts.IsAssignable(first, pt)))
        {
            EmitObject(values[0], l, inner);
            l.Add(new GNode { Op = Xbf2Opcode.SetValue, Prop = p });
            return;
        }

        bool dict = pt is not null && _ts.IsDictionary(pt);
        l.Add(new GNode { Op = Xbf2Opcode.PushScopeGetValue, Prop = p });
        foreach (XElement v in values)
        {
            EmitObject(v, l, inner);
            if (dict)
            {
                l.Add(new GNode { Op = Xbf2Opcode.AddToDictionaryWithKey, Const = Str(KeyOf(v)) });
            }
            else
            {
                l.Add(new GNode { Op = Xbf2Opcode.AddToCollection });
            }
        }

        l.Add(new GNode { Op = Xbf2Opcode.PopScope });
    }

    private string KeyOf(XElement v)
    {
        if (Directive(v, "Key") is { } key)
        {
            return key;
        }

        XType t = TypeOf(v);
        if (_ts.DerivesFrom(t, GenXbfTypeSystem.TStyle) && v.Attribute("TargetType") is { } tt)
        {
            return ResolveTypeName(v, tt.Value).FullName;
        }

        if (Directive(v, "Name") is { } name)
        {
            return name;
        }

        throw new GenXbfException($"Dictionary item {v.Name.LocalName} has no key.");
    }

    private XType ResolveTypeName(XElement scope, string text)
    {
        int colon = text.IndexOf(':');
        string ns = colon > 0 ? scope.GetNamespaceOfPrefix(text[..colon])?.NamespaceName ?? throw new GenXbfException($"Unknown prefix in {text}.") : scope.GetDefaultNamespace().NamespaceName;
        return _ts.ResolveElement(ns, colon > 0 ? text[(colon + 1)..] : text);
    }

    // ---- Resource dictionaries ----

    private sealed record RdEntry(string Key, bool Implicit, GNode Token);

    private void EmitImplicitDictionary(XProp p, List<XElement> values, GNodeList l, Ctx ctx)
    {
        l.Add(new GNode { Op = Xbf2Opcode.PushScopeGetValue, Prop = p });
        GNodeList sub = NewSub();
        sub.Add(new GNode { Op = Xbf2Opcode.PushScopeGetValue, Prop = p });
        var entries = new List<RdEntry>();
        foreach (XElement v in values)
        {
            GNode token = EmitObject(v, sub, ctx);
            bool isImplicit = Directive(v, "Key") is null;
            string key = KeyOf(v);
            entries.Add(new RdEntry(key, isImplicit, token));
            sub.Add(new GNode { Op = Xbf2Opcode.AddToDictionaryWithKey, Const = Str(key) });
        }

        l.Add(new GNode { Op = Xbf2Opcode.SetCustomRuntimeData, Sub = sub, RuntimeData = per => BuildRd(per, entries) });
        l.Add(new GNode { Op = Xbf2Opcode.PopScope });
    }

    private void EmitExplicitDictionaryBody(XElement e, XType t, GNodeList l, Ctx ctx, bool isRoot, GNode open)
    {
        EmitAttributes(e, t, l, ctx);
        EmitMembers(e, t, l, ctx, skip: c => !IsPropertyElement(c));
        GNodeList sub = NewSub();
        if (isRoot)
        {
            foreach (GNode n in _rootContext)
            {
                sub.Add(new GNode { Op = n.Op, Xmlns = n.Xmlns, Text = n.Text });
            }
        }

        sub.Add(new GNode { Op = open.Op, Type = open.Type });
        var entries = new List<RdEntry>();
        foreach (XElement v in ContentChildren(e))
        {
            GNode token = EmitObject(v, sub, ctx);
            entries.Add(new RdEntry(KeyOf(v), Directive(v, "Key") is null, token));
        }

        l.Add(new GNode { Op = Xbf2Opcode.SetCustomRuntimeData, Sub = sub, RuntimeData = per => BuildRd(per, entries) });
    }

    private static int CompareKeys(string a, string b)
    {
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++)
        {
            if (a[i] != b[i])
            {
                return b[i].CompareTo(a[i]);
            }
        }

        return a.Length.CompareTo(b.Length);
    }

    private static Xbf2CustomRuntimeData BuildRd(GenXbfPersister per, List<RdEntry> entries)
    {
        var rd = new Xbf2ResourceDictionaryRuntimeData { Type = Xbf2CustomRuntimeDataType.ResourceDictionaryV3 };
        foreach (RdEntry en in entries.Where(x => !x.Implicit).OrderBy(x => x.Key, Comparer<string>.Create(CompareKeys)))
        {
            rd.Resources.Add(new Xbf2ResourceEntry(new Xbf2ResourceKey(per.StrRef(en.Key)), [(uint)en.Token.Offset]));
        }

        foreach (RdEntry en in entries.Where(x => x.Implicit).OrderBy(x => x.Key, Comparer<string>.Create(CompareKeys)))
        {
            rd.ImplicitResources.Add(new Xbf2ResourceEntry(new Xbf2ResourceKey(per.StrRef(en.Key)), [(uint)en.Token.Offset]));
        }

        return rd;
    }

    // ---- Templates ----

    private void EmitTemplateBody(XElement e, XType t, GNodeList l, Ctx ctx)
    {
        XType? target = null;
        EmitAttributes(e, t, l, ctx, a =>
        {
            if (a.Name == "TargetType")
            {
                target = ResolveTypeName(e, a.Value);
            }

            return false;
        });

        List<XElement> content = ContentChildren(e).ToList();
        EmitMembers(e, t, l, ctx, skip: c => !IsPropertyElement(c));
        if (content.Count == 0)
        {
            return;
        }

        if (content.Count > 1)
        {
            throw new GenXbfException("A template has more than one root element.");
        }

        GNodeList sub = NewSub();
        var inner = new Ctx { Sr = [], Tr = [], TemplateTarget = target ?? ctx.TemplateTarget, OuterTemplate = ctx.Sr is not null ? ctx : ctx.OuterTemplate };
        EmitObject(content[0], sub, inner);
        l.Add(new GNode
        {
            Op = Xbf2Opcode.SetDeferredProperty,
            Prop = _ts.TrustedProp(GenXbfTypeSystem.PTemplate),
            Sub = sub,
            StaticResources = inner.Sr,
            ThemeResources = inner.Tr,
        });
    }

    // ---- Styles ----

    private void EmitStyleBody(XElement e, XType t, GNodeList l, Ctx ctx)
    {
        XType? target = null;
        if (e.Attribute("TargetType") is { } tt)
        {
            target = ResolveTypeName(e, tt.Value);
        }

        if (e.Elements().FirstOrDefault(c => IsPropertyElement(c) && c.Name.LocalName != "Style.Setters") is { } unsupported)
        {
            throw new GenXbfException($"Unsupported property element {unsupported.Name.LocalName} in a style.");
        }

        EmitAttributes(e, t, l, ctx);
        GNodeList sub = NewSub();
        sub.Add(new GNode { Op = Xbf2Opcode.PushScope });
        var setters = new List<Func<GenXbfPersister, Xbf2StyleSetter>>();
        IEnumerable<XElement> setterElements = ContentChildren(e).Concat(e.Elements().Where(c => c.Name.LocalName == "Style.Setters").SelectMany(c => c.Elements()));
        foreach (XElement s in setterElements)
        {
            setters.Add(EmitStyleSetter(s, target, sub, ctx));
        }

        sub.Add(new GNode { Op = Xbf2Opcode.PopScope });
        l.Add(new GNode
        {
            Op = Xbf2Opcode.SetCustomRuntimeData,
            Sub = sub,
            RuntimeData = per =>
            {
                var rd = new Xbf2StyleRuntimeData { Type = Xbf2CustomRuntimeDataType.StyleV2 };
                foreach (Func<GenXbfPersister, Xbf2StyleSetter> f in setters)
                {
                    rd.Setters.Add(f(per));
                }

                return rd;
            },
        });
    }

    private Func<GenXbfPersister, Xbf2StyleSetter> EmitStyleSetter(XElement s, XType? target, GNodeList sub, Ctx ctx)
    {
        string propName = s.Attribute("Property")?.Value ?? throw new GenXbfException("A style setter has no Property.");
        XProp? p = ResolveSetterProperty(s, target, propName, out XType? declaring);
        string shortName = propName.Trim('(', ')');
        shortName = shortName[(shortName.IndexOf('.') + 1)..];
        if (p is { IsCustom: true })
        {
            // GenXbf leaves app-defined setter properties unresolved: name plus declaring type.
            declaring = p.Declaring;
            p = null;
        }

        var flags = p is not null ? Xbf2StyleSetterFlags.IsPropertyResolved : Xbf2StyleSetterFlags.None;
        Xbf2StyleSetter Make(GenXbfPersister per, Xbf2StyleSetterFlags f, Xbf2Constant? c = null, GNode? token = null, string? str = null)
        {
            return new Xbf2StyleSetter
            {
                Flags = f,
                Property = p is not null ? per.PropRef(p) : null,
                PropertyName = p is null ? per.StrRef(shortName) : null,
                DeclaringType = p is null ? per.TypeRef(declaring ?? target ?? throw new GenXbfException($"Setter {propName} has no target type.")) : null,
                ConstantValue = c is { } cc ? per.Const(cc) : null,
                Token = token is not null ? (uint)token.Offset : null,
                StringValue = str is not null ? per.StrRef(str) : null,
            };
        }

        List<XElement> valueElements = [.. s.Elements().Where(c => c.Name.LocalName == "Setter.Value").Elements()];
        if (valueElements.Count > 1)
        {
            throw new GenXbfException($"Setter {propName} has more than one value.");
        }

        XElement? valueElement = valueElements.FirstOrDefault();
        if (valueElement is not null)
        {
            GNode token = EmitObject(valueElement, sub, ctx);
            sub.Add(new GNode { Op = Xbf2Opcode.SetValue, Prop = _ts.TrustedProp(GenXbfTypeSystem.PSetterValue) });
            return per => Make(per, flags | Xbf2StyleSetterFlags.HasObjectValue, token: token);
        }

        string value = s.Attribute("Value")?.Value ?? throw new GenXbfException($"Setter {propName} has no value.");
        if (XamlMarkupExtensionParser.TryParse(value, out XamlMarkupExtension? me))
        {
            XProp valueProp = _ts.TrustedProp(GenXbfTypeSystem.PSetterValue);
            switch (me!.TypeName)
            {
                case "StaticResource":
                {
                    string key = SingleArgument(me, "ResourceKey");
                    GNode token = sub.Add(new GNode { Op = Xbf2Opcode.SetValueFromStaticResource, Prop = valueProp, Const = Str(key) });
                    ctx.AddSr(key);
                    return per => Make(per, flags | Xbf2StyleSetterFlags.HasStaticResourceValue, token: token);
                }

                case "ThemeResource":
                {
                    string key = SingleArgument(me, "ResourceKey");
                    GNode token = sub.Add(new GNode { Op = Xbf2Opcode.SetValueFromThemeResource, Prop = valueProp, Const = Str(key) });
                    ctx.AddTr(key);
                    return per => Make(per, flags | Xbf2StyleSetterFlags.HasThemeResourceValue, token: token);
                }

                default:
                    throw new GenXbfException($"Unsupported markup extension {me.TypeName} in a style setter.");
            }
        }

        Xbf2Constant cv = (p is not null ? TryConvert(p.Type, value, out _) : null) ?? Str(value);
        return per => Make(per, flags | Xbf2StyleSetterFlags.HasContainerValue, c: cv);
    }

    private XProp? ResolveSetterProperty(XElement scope, XType? target, string name, out XType? declaring)
    {
        name = name.Trim('(', ')');
        int dot = name.IndexOf('.');
        if (dot > 0)
        {
            XType owner = ResolveTypeName(scope, name[..dot]);
            declaring = owner;
            return _ts.ResolveProperty(owner, name[(dot + 1)..]);
        }

        declaring = target;
        return target is null ? null : _ts.ResolveProperty(target, name);
    }

    // ---- Visual state groups ----

    private void EmitVisualStateGroups(XProp p, List<XElement> groups, GNodeList l, Ctx ctx)
    {
        l.Add(new GNode { Op = Xbf2Opcode.PushScopeGetValue, Prop = p });
        GNodeList sub = NewSub();
        sub.Add(new GNode { Op = Xbf2Opcode.PushScope });
        GNode entire = sub.Add(new GNode { Op = Xbf2Opcode.PushScopeGetValue, Prop = p });
        // GenXbf 26100 sometimes also lists the first group's x:ConnectionId value in SeenNameDirectives
        // (seemingly an uninitialized "inside x:Name" flag in its name capturer). We emit the clean list.
        var vsm = new VsmCtx();
        Ctx inner = ctx.Child();
        inner.Vsm = vsm;
        foreach (XElement g in groups)
        {
            EmitObject(g, sub, inner);
            sub.Add(new GNode { Op = Xbf2Opcode.AddToCollection });
        }

        sub.Add(new GNode { Op = Xbf2Opcode.PopScope });
        l.Add(new GNode
        {
            Op = Xbf2Opcode.SetCustomRuntimeData,
            Sub = sub,
            RuntimeData = per =>
            {
                var rd = new Xbf2VisualStateRuntimeData
                {
                    Type = Xbf2CustomRuntimeDataType.VisualStateGroupCollectionV5,
                    EntireCollectionToken = (uint)entire.Offset,
                    UnexpectedTokens = vsm.UnexpectedTokens,
                };
                foreach (VsmState s in vsm.States)
                {
                    rd.StateToGroupMap.Add((uint)s.Group);
                    var vs = new Xbf2VisualState
                    {
                        Name = per.StrRef(s.Name ?? ""),
                        StoryboardToken = s.Storyboard is { } sb ? (uint)sb.Offset : (uint)entire.Offset,
                        HasStoryboard = s.Storyboard is not null,
                    };
                    vs.DeferredSetterTokens.AddRange(s.Setters.Select(x => (uint)x.Offset));
                    rd.States.Add(vs);
                }

                foreach (VsmGroup g in vsm.Groups)
                {
                    rd.Groups.Add(new Xbf2VisualStateGroup(per.StrRef(g.Name ?? ""), g.HasDynamicTimelines, (uint)g.Self.Offset));
                }

                for (int i = 0; i < vsm.Transitions.Count; i++)
                {
                    VsmTransition tr = vsm.Transitions[i];
                    rd.Transitions.Add(new Xbf2VisualTransition(per.StrRef(tr.To ?? ""), per.StrRef(tr.From ?? ""), (uint)tr.Self.Offset));
                }

                for (int i = 0; i < vsm.Transitions.Count; i++)
                {
                    VsmTransition tr = vsm.Transitions[i];
                    rd.TransitionLookup.Add(new Xbf2TransitionLookupEntry(StateIndex(tr.From), StateIndex(tr.To), (uint)i));
                }

                uint StateIndex(string? name)
                {
                    int idx = name is null ? -1 : vsm.States.FindIndex(x => x.Name == name);
                    return idx < 0 ? uint.MaxValue : (uint)idx;
                }

                foreach (string n in vsm.Names)
                {
                    rd.SeenNameDirectives.Add(per.StrRef(n));
                }

                return rd;
            },
        });
        l.Add(new GNode { Op = Xbf2Opcode.PopScope });
    }

    // ---- Values ----

    private static Xbf2Constant Str(string s) => new(Xbf2ConstantType.SharedString, new GStr(s));

    private void EmitPropertyText(XType owner, XProp p, string value, GNodeList l, Ctx ctx)
    {
        if (XamlMarkupExtensionParser.TryParse(value, out XamlMarkupExtension? me))
        {
            EmitMarkupExtension(owner, p, me!, l, ctx);
            return;
        }

        if (value.StartsWith("{}", StringComparison.Ordinal))
        {
            value = value[2..];
        }

        XType? pt = p.Type;
        if (pt is { IsCustom: false, Id: GenXbfTypeSystem.TTypeName })
        {
            l.Add(new GNode { Op = Xbf2Opcode.SetValueTypeConvertedResolvedType, Prop = p, Type = ResolveTypeName(_root, value) });
            return;
        }

        Xbf2Constant? c = TryConvert(pt, value, out bool keep);
        if (c is null)
        {
            l.Add(new GNode { Op = Xbf2Opcode.SetValueTypeConvertedConstant, Prop = p, Const = Str(value) });
        }
        else
        {
            l.Add(new GNode { Op = keep ? Xbf2Opcode.SetValueTypeConvertedConstant : Xbf2Opcode.SetValueConstant, Prop = p, Const = c });
        }
    }

    private void EmitMarkupExtension(XType owner, XProp p, XamlMarkupExtension me, GNodeList l, Ctx ctx)
    {
        switch (me.TypeName)
        {
            case "StaticResource":
            {
                string key = SingleArgument(me, "ResourceKey");
                l.Add(new GNode { Op = Xbf2Opcode.SetValueFromStaticResource, Prop = p, Const = Str(key) });
                ctx.AddSr(key);
                return;
            }

            case "ThemeResource":
            {
                string key = SingleArgument(me, "ResourceKey");
                l.Add(new GNode { Op = Xbf2Opcode.SetValueFromThemeResource, Prop = p, Const = Str(key) });
                ctx.AddTr(key);
                return;
            }

            case "TemplateBinding":
            {
                string name = SingleArgument(me, "Property");
                XType target = ctx.TemplateTarget ?? throw new GenXbfException("TemplateBinding outside a ControlTemplate with a TargetType.");
                XProp? src = _ts.ResolveProperty(target, name);
                if (src is { IsCustom: false })
                {
                    // Framework source property: a direct template binding (GenXbf does not check type compatibility).
                    l.Add(new GNode { Op = Xbf2Opcode.SetValueFromTemplateBinding, Prop = p, Prop2 = src });
                    return;
                }

                l.Add(new GNode { Op = Xbf2Opcode.PushScopeCreateTypeBeginInit, Type = _ts.Trusted(GenXbfTypeSystem.TTemplateBinding) });
                l.Add(new GNode { Op = Xbf2Opcode.SetValueTypeConvertedConstant, Prop = _ts.TrustedProp(GenXbfTypeSystem.PTemplateBindingProperty), Const = Str(name) });
                l.Add(new GNode { Op = Xbf2Opcode.EndInitPopScope });
                l.Add(new GNode { Op = Xbf2Opcode.SetValueFromMarkupExtension, Prop = p });
                return;
            }

            case "Binding":
            {
                XType bt = _ts.Trusted(GenXbfTypeSystem.TBinding);
                l.Add(new GNode { Op = Xbf2Opcode.PushScopeCreateTypeBeginInit, Type = bt });
                if (Positional(me) is { } path)
                {
                    EmitPropertyText(bt, _ts.ResolveProperty(bt, "Path")!, path, l, ctx);
                }

                foreach (XamlMarkupExtensionArgument argument in me.Arguments)
                {
                    if (argument.Name is { } k)
                    {
                        EmitPropertyText(bt, _ts.ResolveProperty(bt, k) ?? throw new GenXbfException($"Unknown Binding property {k}."), argument.Value, l, ctx);
                    }
                }

                l.Add(new GNode { Op = Xbf2Opcode.EndInitPopScope });
                l.Add(new GNode { Op = Xbf2Opcode.SetValueFromMarkupExtension, Prop = p });
                return;
            }

            case "x:Null":
                l.Add(new GNode { Op = Xbf2Opcode.SetValueConstant, Prop = p, Const = Xbf2Constant.NullString });
                return;

            default:
                throw new GenXbfException($"Unsupported markup extension {{{me.TypeName}}}.");
        }
    }

    private static string? Positional(XamlMarkupExtension me)
    {
        List<XamlMarkupExtensionArgument> positional = [.. me.Arguments.Where(a => a.Name is null)];
        return positional.Count > 1
            ? throw new GenXbfException($"Markup extension {{{me.TypeName}}} has more than one positional argument.")
            : positional.FirstOrDefault()?.Value;
    }

    /// <summary>Gets the argument of an extension that takes one, given by position or by name.</summary>
    private static string SingleArgument(XamlMarkupExtension me, string name)
    {
        return Positional(me)
            ?? me.Arguments.FirstOrDefault(a => a.Name == name)?.Value
            ?? throw new GenXbfException($"Markup extension {{{me.TypeName}}} has no {name}.");
    }

    /// <summary>Converts text to a typed constant, or returns <see langword="null"/> to leave the conversion to the runtime.</summary>
    private Xbf2Constant? TryConvert(XType? t, string text, out bool keepTypeConvert)
    {
        keepTypeConvert = false;
        if (t is null)
        {
            return Str(text);
        }

        XType? trusted = t.IsCustom ? null : t;
        if (trusted is null)
        {
            return null;
        }

        string s = text.Trim();
        switch (trusted.Id)
        {
            case GenXbfTypeSystem.TString:
            case GenXbfTypeSystem.TObject:
                return text.Length == 0 ? Xbf2Constant.NullString : Str(text);
            case GenXbfTypeSystem.TInt32:
                return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i) ? new Xbf2Constant(Xbf2ConstantType.Signed, i) : null;
            case GenXbfTypeSystem.TBoolean:
                return bool.TryParse(s, out bool b) ? (b ? Xbf2Constant.True : Xbf2Constant.False) : null;
            case GenXbfTypeSystem.TDouble:
            case GenXbfTypeSystem.TLength:
                return TryDouble(s, out float f) ? new Xbf2Constant(Xbf2ConstantType.Float, f) : null;
            case GenXbfTypeSystem.TThickness:
            {
                float[]? v = Floats(s);
                return v?.Length switch
                {
                    1 => new Xbf2Constant(Xbf2ConstantType.Thickness, new XbfThickness(v[0], v[0], v[0], v[0])),
                    2 => new Xbf2Constant(Xbf2ConstantType.Thickness, new XbfThickness(v[0], v[1], v[0], v[1])),
                    4 => new Xbf2Constant(Xbf2ConstantType.Thickness, new XbfThickness(v[0], v[1], v[2], v[3])),
                    _ => null,
                };
            }

            case GenXbfTypeSystem.TGridLength:
                if (string.Equals(s, "Auto", StringComparison.OrdinalIgnoreCase))
                {
                    return new Xbf2Constant(Xbf2ConstantType.GridLength, new XbfGridLength(0, 1));
                }

                if (s.EndsWith('*'))
                {
                    string n = s[..^1];
                    return n.Length == 0 ? new Xbf2Constant(Xbf2ConstantType.GridLength, new XbfGridLength(2, 1))
                        : TryDouble(n, out float sv) ? new Xbf2Constant(Xbf2ConstantType.GridLength, new XbfGridLength(2, sv)) : null;
                }

                return TryDouble(s, out float px) ? new Xbf2Constant(Xbf2ConstantType.GridLength, new XbfGridLength(1, px)) : null;
            case GenXbfTypeSystem.TColor:
                return TryColor(s, out uint col) ? new Xbf2Constant(Xbf2ConstantType.Color, col) : null;
            case GenXbfTypeSystem.TBrush:
                keepTypeConvert = true;
                return TryColor(s, out uint bc) ? new Xbf2Constant(Xbf2ConstantType.Color, bc) : null;
            case GenXbfTypeSystem.TKeyTime:
                keepTypeConvert = true;
                return TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out TimeSpan ts) ? new Xbf2Constant(Xbf2ConstantType.Float, (float)ts.TotalSeconds) : null;
        }

        if (_ts.Schema.IsEnum(trusted.Id))
        {
            return _ts.Schema.TryParseEnum(trusted.Id, s, out uint ev) ? new Xbf2Constant(Xbf2ConstantType.Enum, new Xbf2EnumValue(trusted.Id, ev)) : null;
        }

        return null;
    }

    private static bool TryDouble(string s, out float f)
    {
        if (string.Equals(s, "Auto", StringComparison.OrdinalIgnoreCase))
        {
            f = float.NaN;
            return true;
        }

        bool ok = double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d);
        f = (float)d;
        return ok;
    }

    private static float[]? Floats(string s)
    {
        string[] parts = s.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries);
        var r = new float[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!TryDouble(parts[i], out r[i]))
            {
                return null;
            }
        }

        return r;
    }

    private static bool TryColor(string s, out uint argb)
    {
        argb = 0;
        if (s.StartsWith('#'))
        {
            string h = s[1..];
            if (!uint.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v))
            {
                return false;
            }

            switch (h.Length)
            {
                case 8: argb = v; return true;
                case 6: argb = 0xFF000000 | v; return true;
                case 4:
                    argb = Expand(v >> 12) << 24 | Expand(v >> 8) << 16 | Expand(v >> 4) << 8 | Expand(v);
                    return true;
                case 3:
                    argb = 0xFF000000 | Expand(v >> 8) << 16 | Expand(v >> 4) << 8 | Expand(v);
                    return true;
                default: return false;
            }
        }

        System.Drawing.Color c = System.Drawing.Color.FromName(s);
        if (!c.IsKnownColor || c.IsSystemColor)
        {
            return false;
        }

        argb = (uint)c.ToArgb();
        return true;

        static uint Expand(uint n) => (n & 0xF) * 0x11;
    }
}
