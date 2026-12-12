namespace CqrsLens.Tests.Hardening;

/// <summary>Throwaway on-disk solution used by the 2026-12 hardening regression tests.</summary>
internal sealed class HardeningFixture : IDisposable
{
    public HardeningFixture(string name)
    {
        Root = Path.Combine(Path.GetTempPath(), $"cqrslens-hardening-{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public HardeningFixture File(string relativePath, string contents)
    {
        var path = Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, contents);
        return this;
    }

    public HardeningFixture Project(string name, string? extraItems = null, string sdk = "Microsoft.NET.Sdk") => File($"{name}/{Path.GetFileName(name)}.csproj", $"""
        <Project Sdk="{sdk}">
          <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
          <ItemGroup><Using Include="MediatR" /></ItemGroup>
          {extraItems ?? ""}
        </Project>
        """);

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch { /* best effort */ }
    }
}
