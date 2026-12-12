using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// Cross-solution microservices: the project facts that link solutions without guessing. A package id must be the one MSBuild
/// would publish (Directory.Build.props often sets <c>AssemblyName</c> through <c>$(MSBuildProjectName)</c>), and Protobuf items
/// must keep their server/client role.
/// </summary>
public sealed class WorkspaceProjectEvaluationTests
{
    [Fact]
    public void AssemblyNameFromDirectoryBuildProps_SubstitutesMsBuildProjectName()
    {
        using var fx = new HardeningFixture("ws-assemblyname");
        fx.File("Directory.Build.props", """
              <Project><PropertyGroup>
                <AssemblyName>Acme.$(MSBuildProjectName)</AssemblyName>
              </PropertyGroup></Project>
              """)
          .Project("Orders.Contracts")
          .File("Billing/Billing.csproj", """
              <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
                <TargetFramework>net8.0</TargetFramework><PackageId>Acme.Billing.Client</PackageId>
              </PropertyGroup></Project>
              """)
          .File("Odd/Odd.csproj", """
              <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
                <TargetFramework>net8.0</TargetFramework><AssemblyName>$(Company).Odd</AssemblyName>
              </PropertyGroup></Project>
              """);

        var projects = CsprojParser.LoadProjects(fx.Root).ToDictionary(p => p.Name);

        Assert.Equal("Acme.Orders.Contracts", projects["Orders.Contracts"].AssemblyName);
        Assert.Equal("Acme.Orders.Contracts", projects["Orders.Contracts"].PublishedPackageId);
        Assert.Equal("Acme.Billing.Client", projects["Billing"].PublishedPackageId);
        // An unevaluated property is not guessed: the props value stays, the csproj expression is ignored.
        Assert.Equal("Acme.Odd", projects["Odd"].AssemblyName);
    }

    [Fact]
    public void ProjectWithoutNameProperties_PublishesUnderItsProjectName()
    {
        using var fx = new HardeningFixture("ws-plain-name");
        fx.Project("Plain");

        var plain = Assert.Single(CsprojParser.LoadProjects(fx.Root));

        Assert.Null(plain.AssemblyName);
        Assert.Null(plain.PackageId);
        Assert.Equal("Plain", plain.PublishedPackageId);
    }

    [Fact]
    public void ProtobufItems_KeepTheirRole_AndResolveAgainstTheProjectDirectory()
    {
        using var fx = new HardeningFixture("ws-protobuf");
        fx.File("Basket.Api/Basket.Api.csproj", """
              <Project Sdk="Microsoft.NET.Sdk.Web">
                <ItemGroup>
                  <Protobuf Include="..\protos\basket.proto" GrpcServices="Server" />
                  <Protobuf Include="Protos\shared.proto" />
                  <Protobuf Include="Protos\*.proto" GrpcServices="Client" />
                  <Protobuf Include="Protos\expr.proto" GrpcServices="$(Mode)" />
                </ItemGroup>
              </Project>
              """)
          .File("Web/Web.csproj", """
              <Project Sdk="Microsoft.NET.Sdk.Web">
                <ItemGroup><Protobuf Include="../protos/basket.proto"><GrpcServices>client</GrpcServices></Protobuf></ItemGroup>
              </Project>
              """);

        var projects = CsprojParser.LoadProjects(fx.Root).ToDictionary(p => p.Name);
        var protos = Path.GetFullPath(Path.Combine(fx.Root, "protos", "basket.proto")).Replace('\\', '/');

        Assert.Equal(
            [new ProtobufItem(protos, "Server"), new ProtobufItem(Path.GetFullPath(Path.Combine(fx.Root, "Basket.Api", "Protos", "shared.proto")).Replace('\\', '/'), "Both")],
            projects["Basket.Api"].ProtobufItems);
        Assert.Equal([new ProtobufItem(protos, "Client")], projects["Web"].ProtobufItems);
    }

    [Fact]
    public void ProjectDiscoveryMemoClone_CopiesTheNewFacts()
    {
        var source = new ProjectInfo { Name = "A", FilePath = "/r/A/A.csproj", DirectoryPath = "/r/A", AssemblyName = "X.A", PackageId = "X.A.Pkg" };
        source.ProtobufItems.Add(new ProtobufItem("/r/a.proto", "Server"));

        var copy = ProjectDiscoveryMemo.Clone(source);

        Assert.Equal("X.A", copy.AssemblyName);
        Assert.Equal("X.A.Pkg", copy.PackageId);
        Assert.Equal(source.ProtobufItems, copy.ProtobufItems);
        Assert.NotSame(source.ProtobufItems, copy.ProtobufItems);
    }
}
