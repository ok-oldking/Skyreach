using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Skyreach.Core.Platform;

namespace Skyreach.App.Tests;

/// <summary>The app's target framework offers every Windows API, so the compiler does not notice when one gets into the shared code.</summary>
public class PlatformBoundaryTests
{
    private static T Read<T>(Type of, Func<MetadataReader, T> read)
    {
        using var file = new PEReader(File.OpenRead(of.Assembly.Location));
        return read(file.GetMetadataReader());
    }

    private static List<string> References(MetadataReader reader) =>
        reader.AssemblyReferences.Select(r => reader.GetString(reader.GetAssemblyReference(r).Name)).ToList();

    private static List<string> NativeLibraries(MetadataReader reader) => Enumerable.Range(1, reader.GetTableRowCount(TableIndex.ModuleRef))
        .Select(row => reader.GetString(reader.GetModuleReference(MetadataTokens.ModuleReferenceHandle(row)).Name)).Order().ToList();

    private static readonly string[] WindowsOnly = ["Microsoft.Windows.SDK.NET", "WinRT.Runtime", "Microsoft.Win32.Registry", "NAudio.Wasapi", "Interop.UIAutomationClient"];

    [Fact]
    public void TheAppOnlyAsksTheWindowsLibraryForItsServices() => Read(typeof(App), reader =>
    {
        Assert.Empty(NativeLibraries(reader));
        Assert.Empty(References(reader).Intersect(WindowsOnly));
        var used = reader.TypeReferences.Select(reader.GetTypeReference)
            .Where(t => t.ResolutionScope.Kind == HandleKind.AssemblyReference &&
                reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)t.ResolutionScope).Name) == "Skyreach.Platform.Windows")
            .Select(t => reader.GetString(t.Name));
        Assert.Equal(["WindowsDesktop"], used);
        return true;
    });

    /// <summary>What is left in Core works without these on other systems or says that it cannot. Nothing should join them.</summary>
    [Fact]
    public void CoreGetsNoMoreWindowsLibraries() => Read(typeof(PlatformServices), reader =>
    {
        Assert.Equal(["advapi32.dll", "crypt32.dll", "kernel32.dll", "winsqlite3"], NativeLibraries(reader));
        Assert.Empty(References(reader).Intersect(WindowsOnly));
        return true;
    });
}
