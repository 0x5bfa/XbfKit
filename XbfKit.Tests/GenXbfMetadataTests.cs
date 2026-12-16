using Microsoft.VisualStudio.TestTools.UnitTesting;
using XbfKit.Compilation.GenXbf;
using XbfKit.Schema;

namespace XbfKit.Tests;

[TestClass]
public sealed class GenXbfMetadataTests
{
    [TestMethod]
    public void ProviderResolvesAppTypesAndInheritedMembers()
    {
        const string appNamespace = "using:Example.Controls";
        var frameworkType = new TestType("Windows.UI.Xaml.Controls.Button");
        var appBase = new TestType("Example.Controls.WidgetBase", frameworkType,
            new TestMember("Label", "System.String", "Example.Controls.WidgetBase"));
        var appType = new TestType("Example.Controls.Widget", appBase);
        var provider = new TestProvider(new Dictionary<string, IGenXbfTypeInfo>
        {
            [appBase.FullName] = appBase,
            [appType.FullName] = appType,
        });
        var types = new GenXbfTypeSystem(XbfSchemaCatalog.Get(XbfDialect.WUX), provider)
        {
            XmlNamespaces = [GenXbfTypeSystem.PresentationNs, appNamespace],
        };

        XType widget = types.ResolveElement(appNamespace, "Widget");
        Assert.IsTrue(widget.IsCustom);
        Assert.AreEqual(appType.FullName, widget.FullName);
        Assert.AreEqual(1, widget.XmlnsIndex);
        Assert.AreSame(appType, widget.Info);
        XType? baseType = widget.Base;
        Assert.IsNotNull(baseType);
        Assert.AreSame(appBase, baseType.Info);
        Assert.AreEqual(frameworkType.FullName, types.TrustedAncestor(widget)?.FullName);

        XProp? label = types.ResolveProperty(widget, "Label");
        Assert.IsNotNull(label);
        Assert.IsTrue(label.IsCustom);
        Assert.AreSame(baseType, label.Declaring);
        Assert.AreEqual("Windows.Foundation.String", label.Type?.FullName);
        Assert.AreSame(label, types.ContentProperty(widget));

        XProp? content = types.ResolveProperty(widget, "Content");
        Assert.IsNotNull(content);
        Assert.AreEqual((ushort)832, content.Id);
    }

    [TestMethod]
    public void PresentationNamespaceResolvesTrustedTypesAndInheritedMembers()
    {
        var types = new GenXbfTypeSystem(XbfSchemaCatalog.Get(XbfDialect.WUX), provider: null);

        XType button = types.ResolveElement(GenXbfTypeSystem.PresentationNs, "Button");
        Assert.AreEqual((ushort)540, button.Id);
        Assert.AreEqual("Windows.UI.Xaml.Controls.Button", button.FullName);
        Assert.AreSame(button, types.ResolveFullName(button.FullName));

        XProp? content = types.ResolveProperty(button, "Content");
        Assert.IsNotNull(content);
        Assert.AreEqual((ushort)832, content.Id);
        Assert.AreEqual("Windows.UI.Xaml.Controls.ContentControl", content.Declaring.FullName);
        Assert.AreEqual("Windows.Foundation.Object", content.Type?.FullName);
    }

    [TestMethod]
    [DataRow("String", 113)]
    [DataRow("Object", 8)]
    [DataRow("Double", 52)]
    [DataRow("Int32", 76)]
    [DataRow("Boolean", 36)]
    public void NamespaceLessFundamentalNamesResolveToTrustedTypes(string name, int expectedId)
    {
        var types = new GenXbfTypeSystem(XbfSchemaCatalog.Get(XbfDialect.WUX), provider: null);

        XType? type = types.ResolveFullName(name);
        Assert.IsNotNull(type);
        Assert.AreEqual((ushort)expectedId, type.Id);
        Assert.AreSame(type, types.ResolveFullName("System." + name));
        Assert.AreSame(type, types.ResolveElement(GenXbfTypeSystem.XamlNs, name));
    }

    [TestMethod]
    public void UnknownElementTypeThrowsGenXbfException()
    {
        var types = new GenXbfTypeSystem(XbfSchemaCatalog.Get(XbfDialect.WUX), provider: null);

        GenXbfException exception = TestUtilities.AssertThrows<GenXbfException>(
            () => types.ResolveElement("using:Example.Controls", "Unknown"));
        Assert.AreEqual("Unknown XAML type {using:Example.Controls}Unknown.", exception.Message);
    }

    private sealed record TestProvider(IReadOnlyDictionary<string, IGenXbfTypeInfo> Types) : IGenXbfMetadataProvider
    {
        public IGenXbfTypeInfo? GetType(string fullName) => Types.GetValueOrDefault(fullName);
    }

    private sealed record TestType(
        string FullName,
        IGenXbfTypeInfo? BaseType = null,
        IGenXbfMemberInfo? Member = null) : IGenXbfTypeInfo
    {
        public string? ContentPropertyName => Member?.Name;
        public bool IsCollection => false;
        public bool IsDictionary => false;

        public IGenXbfMemberInfo? GetMember(string name) => Member?.Name == name ? Member : null;
    }

    private sealed record TestMember(
        string Name,
        string? TypeFullName,
        string? DeclaringTypeFullName) : IGenXbfMemberInfo;
}
