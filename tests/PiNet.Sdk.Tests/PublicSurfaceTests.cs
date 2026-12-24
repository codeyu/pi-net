// What programs can see of the SDK is a promise. These tests make a change to it a
// decision: PublicSurface.txt has to be changed too.

using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace PiNet.Sdk.Tests;

public class PublicSurfaceTests
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static string Here([CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;

    // Those of a program: public, or protected in a class that can be derived from.
    private static IEnumerable<MethodBase> Methods(Type type) => type.GetConstructors(Declared).Cast<MethodBase>().Concat(type.GetMethods(Declared))
        .Where(m => m.IsPublic || (!type.IsSealed && (m.IsFamily || m.IsFamilyOrAssembly)));

    private static IEnumerable<Type> Inside(Type type) =>
        type.HasElementType ? Inside(type.GetElementType()!) : type.IsGenericType ? type.GetGenericArguments().SelectMany(Inside).Append(type.GetGenericTypeDefinition()) : [type];

    [Fact]
    public void NoTypeOfTheInnerProjectsIsSeen()
    {
        var sdk = typeof(Agent).Assembly;
        var seen = sdk.GetExportedTypes().SelectMany(t => Methods(t)
            .SelectMany(m => m.GetParameters().Select(p => p.ParameterType).Append((m as MethodInfo)?.ReturnType ?? typeof(void)))
            .Append(t.BaseType ?? typeof(object)).Concat(t.GetInterfaces())).SelectMany(Inside).Distinct();

        Assert.DoesNotContain(seen, t => t.Assembly != sdk && t.Assembly.GetName().Name!.StartsWith("PiNet", StringComparison.Ordinal));
    }

    [Fact]
    public void ThePublicSurfaceIsTheAgreedOne()
    {
        var lines = typeof(Agent).Assembly.GetExportedTypes().OrderBy(t => t.Name, StringComparer.Ordinal).SelectMany(IEnumerable<string> (t) =>
            t.IsEnum ? [$"{t.Name}: {string.Join(", ", Enum.GetNames(t))}"]
            : Methods(t).Where(m => m.GetCustomAttribute<CompilerGeneratedAttribute>() is null || m.IsSpecialName)
                .Where(m => !m.Name.StartsWith("op_", StringComparison.Ordinal))
                .Select(m => $"{t.Name}.{m.Name}({string.Join(", ", m.GetParameters().Select(p => $"{Name(p.ParameterType)} {p.Name}"))}){(m is MethodInfo i ? " " + Name(i.ReturnType) : "")}")
                .Concat(t.GetFields().Select(f => $"{t.Name}.{f.Name} = {f.GetRawConstantValue()}")).Order(StringComparer.Ordinal));
        var file = Path.Combine(Here(), "PublicSurface.txt");
        var now = string.Join('\n', lines) + "\n";
        if (Environment.GetEnvironmentVariable("PINET_ACCEPT_SURFACE") == "1")
        {
            File.WriteAllText(file, now);
        }

        Assert.Equal(File.ReadAllText(file).ReplaceLineEndings("\n"), now);
    }

    private static string Name(Type type) => type.IsGenericType
        ? $"{type.Name[..type.Name.IndexOf('`')]}<{string.Join(", ", type.GetGenericArguments().Select(Name))}>" : type.Name;

    [Fact]
    public void ThePackageNamesTheLibrariesOfTheInnerProjects()
    {
        // They are inside the package, so NuGet does not see what they need.
        static IEnumerable<string> Packages(string project) => XDocument.Load(project).Descendants("PackageReference")
            .Select(p => $"{p.Attribute("Include")!.Value} {p.Attribute("Version")!.Value}");
        var src = Path.Combine(Here(), "..", "..", "src");

        var needed = new[] { "AgentCore", "AgentTool", "Provider", "Runtime" }.SelectMany(p => Packages(Path.Combine(src, $"PiNet.{p}", $"PiNet.{p}.csproj")));

        Assert.Equal(needed.Distinct().Order(), Packages(Path.Combine(src, "PiNet.Sdk", "PiNet.Sdk.csproj")).Order());
    }
}
