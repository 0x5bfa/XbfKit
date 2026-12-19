using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using XbfKit.Compilation.GenXbf;
using XbfKit.IO;

namespace XbfKit.Tests;

[TestClass]
public sealed class GenXbfCompilerTests
{
    private const string Namespaces =
        "xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\"";

    [TestMethod]
    public void AttributesBecomeTypedConstantsAndDecompile()
    {
        XbfDocument document = Compile($"<Grid {Namespaces}><Border x:Name=\"Box\" Width=\"12.5\" Margin=\"1,2\" Visibility=\"Collapsed\" /></Grid>");

        Assert.AreEqual(XbfVersion.Version2_1, document.Version);
        List<Xbf2Instruction> instructions = Instructions(document, 0);
        Xbf2Constant[] constants = [.. instructions.Where(i => i.Opcode == Xbf2Opcode.SetValueConstant).Select(i => i.Constant!.Value)];
        CollectionAssert.AreEqual(
            new[] { Xbf2ConstantType.Float, Xbf2ConstantType.Thickness, Xbf2ConstantType.Enum },
            constants.Select(c => c.Type).ToArray());
        Assert.AreEqual(12.5f, constants[0].Data);
        Assert.AreEqual(new XbfThickness(1, 2, 1, 2), constants[1].Data);

        string xaml = TestUtilities.Decompile(document);
        StringAssert.Contains(xaml, "x:Name=\"Box\"");
        StringAssert.Contains(xaml, "Visibility=\"Collapsed\"");
    }

    [TestMethod]
    public void SourceChecksumDoesNotDependOnLineEndings()
    {
        string xaml = $"<Grid {Namespaces} />";
        byte[] lf = Compile(xaml, source: "a\nb\n").Hash;
        byte[] crlf = Compile(xaml, source: "a\r\nb\r\n").Hash;

        CollectionAssert.AreEqual(crlf, lf);
        Assert.AreEqual(Convert.ToHexString(SHA256.HashData("a\r\nb\r\n"u8)), Encoding.ASCII.GetString(lf));
    }

    [TestMethod]
    public void ClassCheckPrecedesTheRootObject()
    {
        Xbf2Opcode[] opcodes = [.. Instructions(Compile($"<Page {Namespaces} x:Class=\"Example.MainPage\" />"), 0).Select(i => i.Opcode)];

        int check = Array.IndexOf(opcodes, Xbf2Opcode.CheckPeerType);
        Assert.IsTrue(check >= 0);
        Assert.AreEqual(Xbf2Opcode.CreateTypeBeginInit, opcodes[check + 1]);
    }

    [TestMethod]
    public void AppTypesAndMembersUseTheMetadataTables()
    {
        var provider = new Provider(new AppType("Example.Widget", new AppMember("Label", "String", "Example.Widget")));
        XbfDocument document = Compile($"<Grid {Namespaces} xmlns:local=\"using:Example\"><local:Widget Label=\"Hi\" /></Grid>", provider);

        XbfTypeEntry type = document.Metadata.Types.Single();
        XbfPropertyEntry property = document.Metadata.Properties.Single();
        Assert.AreEqual("Widget", document.Metadata.Strings[(int)type.NameStringId]);
        Assert.AreEqual("Label", document.Metadata.Strings[(int)property.NameStringId]);
        StringAssert.Contains(TestUtilities.Decompile(document), "Label=\"Hi\"");
    }

    [TestMethod]
    public void DictionaryKeysAreIndexedAndPointAtTheirObjects()
    {
        XbfDocument document = Compile($"""
            <ResourceDictionary {Namespaces}>
                <SolidColorBrush x:Key="Alpha" Color="#FF102030" />
                <SolidColorBrush x:Key="Beta" Color="Red" />
                <Style TargetType="Button"><Setter Property="Width" Value="10" /></Style>
            </ResourceDictionary>
            """);

        Xbf2ResourceDictionaryRuntimeData data = TestUtilities.RuntimeData<Xbf2ResourceDictionaryRuntimeData>(document).Single();
        Assert.AreEqual(2, data.Resources.Count);
        Assert.AreEqual(1, data.ImplicitResources.Count);
        AssertTokensStartObjects(document, data.Resources.Concat(data.ImplicitResources).SelectMany(r => r.Tokens));
        StringAssert.Contains(TestUtilities.Decompile(document), "x:Key=\"Beta\"");
    }

    [TestMethod]
    public void TemplatesAreDeferredAndListTheResourcesTheyUse()
    {
        XbfDocument document = Compile($$"""
            <ControlTemplate {{Namespaces}} TargetType="Button">
                <Border Background="{TemplateBinding Background}" Style="{StaticResource Frame}" BorderBrush="{ThemeResource Edge}" />
            </ControlTemplate>
            """);

        Xbf2Segment segment = Instructions(document, 0).Single(i => i.Opcode == Xbf2Opcode.SetDeferredProperty).Segment!;
        Assert.AreEqual("Frame", document.Metadata.Strings[segment.StaticResources.Single().ObjectId]);
        Assert.AreEqual("Edge", document.Metadata.Strings[segment.ThemeResources.Single().ObjectId]);
        Assert.IsTrue(Instructions(document, (int)segment.TargetSubstream).Any(i => i.Opcode == Xbf2Opcode.SetValueFromTemplateBinding));
    }

    [TestMethod]
    public void VisualStatesListGroupsStatesAndTransitions()
    {
        XbfDocument document = Compile($"""
            <Grid {Namespaces}>
                <VisualStateManager.VisualStateGroups>
                    <VisualStateGroup x:Name="Common">
                        <VisualStateGroup.Transitions>
                            <VisualTransition From="Normal" To="Pressed" GeneratedDuration="0:0:0.2" />
                        </VisualStateGroup.Transitions>
                        <VisualState x:Name="Normal" />
                        <VisualState x:Name="Pressed">
                            <VisualState.Setters><Setter Target="Box.Opacity" Value="0.5" /></VisualState.Setters>
                        </VisualState>
                    </VisualStateGroup>
                </VisualStateManager.VisualStateGroups>
                <Border x:Name="Box" />
            </Grid>
            """);

        Xbf2VisualStateRuntimeData data = TestUtilities.RuntimeData<Xbf2VisualStateRuntimeData>(document).Single();
        Assert.IsFalse(data.UnexpectedTokens);
        Assert.AreEqual(1, data.Groups.Count);
        CollectionAssert.AreEqual(new[] { "Normal", "Pressed" }, data.States.Select(s => document.Metadata.Strings[s.Name.ObjectId]).ToArray());
        Assert.AreEqual(1, data.States[1].DeferredSetterTokens.Count);
        Assert.AreEqual(new Xbf2TransitionLookupEntry(0, 1, 0), data.TransitionLookup.Single());
        CollectionAssert.AreEqual(
            new[] { "Common", "Normal", "Pressed" },
            data.SeenNameDirectives.Select(n => document.Metadata.Strings[n.ObjectId]).ToArray());
    }

    [TestMethod]
    public void QuotedMarkupExtensionArgumentsKeepTheirCommas()
    {
        XbfDocument document = Compile($$"""<TextBlock {{Namespaces}} Text="{Binding Name, FallbackValue='one, two'}" />""");

        CollectionAssert.Contains(document.Metadata.Strings.ToArray(), "Name");
        CollectionAssert.Contains(document.Metadata.Strings.ToArray(), "one, two");
    }

    [TestMethod]
    [DataRow("<TextBlock {0}>Hello <Run Text=\"world\" /></TextBlock>", "Text mixed with child elements in TextBlock is not supported.")]
    [DataRow("<Grid {0} Nope=\"1\" />", "Unknown property Windows.UI.Xaml.Controls.Grid.Nope.")]
    [DataRow("<Border {0} Style=\"{{StaticResource}}\" />", "Markup extension {StaticResource} has no ResourceKey.")]
    [DataRow("<Border {0} Width=\"{{Binding One, Two}}\" />", "Markup extension {Binding} has more than one positional argument.")]
    [DataRow("<Border {0} Width=\"{{x:Bind One}}\" />", "Unsupported markup extension {x:Bind}.")]
    [DataRow("<Style {0} TargetType=\"Button\"><Style.BasedOn><Style TargetType=\"Button\" /></Style.BasedOn></Style>", "Unsupported property element Style.BasedOn in a style.")]
    [DataRow("<Style {0} TargetType=\"Button\"><Setter Property=\"Content\"><Setter.Value><Grid /><Grid /></Setter.Value></Setter></Style>", "Setter Content has more than one value.")]
    public void UntranslatableInputIsReported(string format, string message)
    {
        string xaml = string.Format(System.Globalization.CultureInfo.InvariantCulture, format, Namespaces);
        GenXbfException exception = TestUtilities.AssertThrows<GenXbfException>(() => Compile(xaml));
        Assert.AreEqual(message, exception.Message);
    }

    [TestMethod]
    public void MalformedXmlIsReportedAsInvalidData()
    {
        TestUtilities.AssertThrows<InvalidDataException>(() => Compile("<Grid"));
    }

    private static XbfDocument Compile(string xaml, IGenXbfMetadataProvider? provider = null, string? source = null)
    {
        using var stream = new MemoryStream();
        GenXbfCompiler.Compile(xaml, Encoding.UTF8.GetBytes(source ?? xaml), provider, stream);
        stream.Position = 0;
        return XbfDocumentReader.Read(stream);
    }

    private static List<Xbf2Instruction> Instructions(XbfDocument document, int substream)
        => [.. ((Xbf2NodeData)document.Nodes).Substreams[substream].Decode().Instructions];

    private static void AssertTokensStartObjects(XbfDocument document, IEnumerable<uint> tokens)
    {
        Xbf2Instruction runtimeData = Instructions(document, 0).Single(i => i.Segment?.RuntimeData is Xbf2ResourceDictionaryRuntimeData);
        List<Xbf2Instruction> target = Instructions(document, (int)runtimeData.Segment!.TargetSubstream);
        foreach (uint token in tokens)
        {
            Assert.AreEqual(Xbf2Opcode.PushScopeCreateTypeBeginInit, target.Single(i => i.Offset == token).Opcode);
        }
    }

    private sealed record Provider(AppType Type) : IGenXbfMetadataProvider
    {
        public IGenXbfTypeInfo? GetType(string fullName) => fullName == Type.FullName ? Type : null;
    }

    private sealed record AppType(string FullName, AppMember Member) : IGenXbfTypeInfo
    {
        public IGenXbfTypeInfo? BaseType => new FrameworkType("Windows.UI.Xaml.Controls.Control");
        public string? ContentPropertyName => null;
        public bool IsDictionary => false;

        public IGenXbfMemberInfo? GetMember(string name) => name == Member.Name ? Member : null;
    }

    private sealed record FrameworkType(string FullName) : IGenXbfTypeInfo
    {
        public IGenXbfTypeInfo? BaseType => null;
        public string? ContentPropertyName => null;
        public bool IsDictionary => false;

        public IGenXbfMemberInfo? GetMember(string name) => null;
    }

    private sealed record AppMember(string Name, string? TypeFullName, string? DeclaringTypeFullName) : IGenXbfMemberInfo;
}
