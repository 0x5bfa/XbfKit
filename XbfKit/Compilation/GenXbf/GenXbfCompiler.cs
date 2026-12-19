using System.Xml;
using System.Xml.Linq;
using XbfKit.IO;
using XbfKit.Schema;

namespace XbfKit.Compilation.GenXbf;

/// <summary>
/// Compiles XAML to XBF 2.1 the way the Windows SDK GenXbf (WUX, build 26100) does, so the output can match
/// genxbf.dll byte for byte. Input is the pass-2 XAML the markup compiler hands to GenXbf.
/// </summary>
public static class GenXbfCompiler
{
    /// <summary>Compiles <paramref name="xaml"/> and writes the XBF document to <paramref name="output"/>.</summary>
    /// <param name="xaml">The XAML text to compile (pass-2 output of the markup compiler).</param>
    /// <param name="sourceFile">The bytes of the original source XAML file, used for the header checksum.</param>
    /// <param name="provider">Metadata for app and library types, or <see langword="null"/>.</param>
    /// <param name="output">The stream that receives the XBF document.</param>
    /// <exception cref="InvalidDataException">The input is not well-formed.</exception>
    /// <exception cref="GenXbfException">The input uses a type, member or XAML feature that cannot be translated.</exception>
    public static void Compile(string xaml, byte[] sourceFile, IGenXbfMetadataProvider? provider, Stream output)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(xaml);
        ArgumentNullException.ThrowIfNull(sourceFile);
        ArgumentNullException.ThrowIfNull(output);

        XDocument doc;
        try
        {
            doc = XDocument.Parse(xaml, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException exception)
        {
            throw new InvalidDataException("The input is not valid XML/XAML.", exception);
        }

        var ts = new GenXbfTypeSystem(XbfSchemaCatalog.Get(XbfDialect.WUX), provider);
        var emitter = new GenXbfEmitter(ts);
        GNodeList main = emitter.Emit(doc);
        var persister = new GenXbfPersister(emitter.XmlNamespaces);
        XbfDocument document = persister.Persist(main, GenXbfPersister.HashSource(sourceFile));
        XbfDocumentWriter.Write(document, output);
    }
}
