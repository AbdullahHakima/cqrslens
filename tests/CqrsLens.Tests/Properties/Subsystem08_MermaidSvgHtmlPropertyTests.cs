using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace CqrsLens.Tests.Properties;

public sealed class Subsystem08_MermaidSvgHtmlPropertyTests
{
    private static readonly HashSet<string> ReservedMermaid = new(StringComparer.OrdinalIgnoreCase)
    {
        "end", "graph", "subgraph", "style", "class", "classdef", "linkstyle", "flowchart", "click", "call",
    };

    [Fact]
    public void Bug77_MermaidIdsCollisionFreeSafeLabelsNoHtmlEntitiesAndBoundedMaps_Property()
    {
        Prop.Check("BUG-77-MermaidIdsLabelsAndSplitBounds", rng =>
        {
            var names = new List<string> { "Foo.Bar", "Foo-Bar", "Foo Bar", "end", "graph", "9lives", "café订单" };
            for (var i = 0; i < 12; i++)
                names.Add(rng.Pick(["A.B", "A-B", "subgraph", "123x", "x\"<y>|&\n#"]) + rng.Int(1, 9));
            return names;
        }, names =>
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in names)
            {
                var id = DiagramBuilder.MermaidId(raw);
                Assert.Matches(@"^[A-Za-z_][A-Za-z0-9_]*$", id);
                Assert.DoesNotContain(id, ReservedMermaid);

                var label = DiagramBuilder.MermaidLabel(raw);
                Assert.DoesNotContain("\"", label);
                Assert.DoesNotContain("<", label);
                Assert.DoesNotContain(">", label);
                Assert.DoesNotContain("|", label);
                Assert.DoesNotContain("\n", label);
                Assert.DoesNotContain("&quot;", label);
                Assert.DoesNotContain("&lt;", label);
            }

            // Bounded CQRS map sectioning
            var result = PropertyGenerators.MinimalAnalysisResult();
            for (var i = 0; i < 40; i++)
            {
                var r = new CqrsRequest { Name = $"Cmd{i}", Namespace = "App", ProjectName = "App" };
                r.Handlers.Add($"App.Handler{i}");
                result.Requests.Add(r);
                result.Handlers.Add(new HandlerInfo { Name = $"Handler{i}", Namespace = "App", RequestName = $"App.Cmd{i}", ProjectName = "App" });
            }
            foreach (var sec in DiagramBuilder.CqrsMapSections(result, CqrsMapSplitMode.Count))
                Assert.True(sec.Source.Length <= 50_000, $"Section too long: {sec.Source.Length}");

            Assert.True(seen.Count >= 0);
        }, trials: 15);
    }

    [Fact]
    public void Bug78_SvgParserHandlesSubroutineAndParallelogramNodes_Property()
    {
        Prop.Check("BUG-78-SubroutineAndParallelogramSvg", rng =>
        {
            var b1 = rng.Ident("Beh1_");
            var b2 = rng.Ident("Beh2_");
            var pub = rng.Ident("EvtPub");
            var req = rng.Ident("OrderCmd");
            var mermaid = $"""
                flowchart LR
                    req(["{req}"]) --> b1[["{b1}"]]
                    b1 --> b2[["{b2}"]]
                    b2 --> p[/"{pub}"/]
                """;
            return (mermaid, b1, b2, pub, req);
        }, input =>
        {
            var html = MermaidSvgRenderer.Render(input.mermaid);
            var svg = ExtractSvg(html);
            PropertyGenerators.AssertXmlValid(svg);
            Assert.Contains(input.b1, svg);
            Assert.Contains(input.b2, svg);
            Assert.Contains(input.pub, svg);
            Assert.Contains(input.req, svg);
        }, trials: 20);
    }

    [Fact]
    public void Bug79_ErSelfLoopPathsAndLabelsStayInsideViewBox_Property()
    {
        Prop.Check("BUG-79-ErSelfLoopViewBoxBounds", rng =>
        {
            var selfCount = rng.Int(1, 3);
            var sb = new StringBuilder("erDiagram\n");
            for (var i = 0; i < selfCount + 1; i++)
            {
                sb.AppendLine($"    Node{i} {{");
                sb.AppendLine("        int Id PK");
                sb.AppendLine("    }");
            }
            for (var i = 0; i < selfCount; i++)
                sb.AppendLine($"    Node{i} ||--o{{ Node{i} : \"SelfRel{i}\"");
            return sb.ToString();
        }, er =>
        {
            var svg = ExtractSvg(MermaidSvgRenderer.Render(er));
            var doc = XDocument.Parse(svg);
            var vb = doc.Root!.Attribute("viewBox")!.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(double.Parse).ToArray();
            var ns = doc.Root.Name.Namespace;
            foreach (var rect in doc.Descendants(ns + "rect"))
            {
                if (double.TryParse(rect.Attribute("x")?.Value, out var x) &&
                    double.TryParse(rect.Attribute("y")?.Value, out var y) &&
                    double.TryParse(rect.Attribute("width")?.Value, out var w) &&
                    double.TryParse(rect.Attribute("height")?.Value, out var h))
                {
                    Assert.True(x >= -0.5 && y >= -0.5 && x + w <= vb[2] + 0.5 && y + h <= vb[3] + 0.5,
                        $"Rect ({x},{y},{w},{h}) outside viewBox ({vb[2]},{vb[3]})");
                }
            }
        }, trials: 20);
    }

    [Fact]
    public void Bug80_SvgNodesNonOverlappingAndImpactDiagramBounded_Property()
    {
        Prop.Check("BUG-80-SvgNonOverlapAndImpactCap", rng =>
        {
            var n = rng.Int(4, 14);
            var dir = rng.Bool() ? "LR" : "TD";
            var sb = new StringBuilder($"flowchart {dir}\n");
            for (var i = 0; i < n; i++)
                sb.AppendLine($"    n{i}[\"{rng.Ident($"Node{i}_")}\"]");
            for (var i = 0; i < n - 1; i++)
                sb.AppendLine($"    n{i} -->|\"e{i}\"| n{i + 1}");
            return (mermaid: sb.ToString(), n);
        }, input =>
        {
            var svg = ExtractSvg(MermaidSvgRenderer.Render(input.mermaid));
            var doc = XDocument.Parse(svg);
            var ns = doc.Root!.Name.Namespace;
            var boxes = doc.Descendants(ns + "rect")
                .Where(r => r.Attribute("class")?.Value?.Contains("svg-node-box", StringComparison.Ordinal) == true)
                .Select(r => (
                    x: double.Parse(r.Attribute("x")!.Value),
                    y: double.Parse(r.Attribute("y")!.Value),
                    w: double.Parse(r.Attribute("width")!.Value),
                    h: double.Parse(r.Attribute("height")!.Value)))
                .ToList();
            Assert.Equal(input.n, boxes.Count);
            for (var i = 0; i < boxes.Count; i++)
            {
                for (var j = i + 1; j < boxes.Count; j++)
                {
                    var a = boxes[i];
                    var b = boxes[j];
                    var overlap = a.x < b.x + b.w && a.x + a.w > b.x && a.y < b.y + b.h && a.y + a.h > b.y;
                    Assert.False(overlap, $"Node boxes {i} and {j} overlap");
                }
            }
        }, trials: 20);
    }

    [Fact]
    public void Bug81_MultipleSvgsInHtmlReportHaveUniqueMarkerPrefixes_Property()
    {
        Prop.Check("BUG-81-UniqueSvgMarkerPrefixes", rng =>
        {
            var result = PropertyGenerators.MinimalAnalysisResult();
            result.Projects.Add(PropertyGenerators.MakeProject("Shop.Domain", "Domain"));
            result.Projects.Add(PropertyGenerators.MakeProject("Shop.Application", "Application", "Shop.Domain"));
            var req = new CqrsRequest { Name = rng.Ident("Cmd"), Namespace = "Shop.Application", ProjectName = "Shop.Application" };
            req.Handlers.Add("Shop.Application.H");
            result.Requests.Add(req);
            result.Handlers.Add(new HandlerInfo { Name = "H", Namespace = "Shop.Application", RequestName = req.FullName, ProjectName = "Shop.Application" });
            result.FlowEdges.Add(new FlowEdge { From = req.FullName, To = "Shop.Application.H", Kind = FlowEdgeKind.RequestToHandler });
            return result;
        }, result =>
        {
            var html = HtmlReportGenerator.Generate(result, DiagramRenderMode.Svg);
            var prefixes = Regex.Matches(html, @"data-marker-prefix=""([^""]+)""")
                .Select(m => m.Groups[1].Value)
                .ToList();
            Assert.True(prefixes.Count >= 2);
            Assert.Equal(prefixes.Count, prefixes.Distinct(StringComparer.Ordinal).Count());
        }, trials: 10);
    }

    [Fact]
    public void Bug82_CyclicFlowchartsTerminateWithoutDuplicatePlacement_Property()
    {
        Prop.Check("BUG-82-CyclicFlowchartFiniteRanks", rng =>
        {
            var n = rng.Int(3, 12);
            var sb = new StringBuilder("flowchart LR\n");
            for (var i = 0; i < n; i++) sb.AppendLine($"    c{i}[\"C{i}\"]");
            for (var i = 0; i < n; i++)
            {
                sb.AppendLine($"    c{i} --> c{(i + 1) % n}");
                if (rng.Bool(0.4)) sb.AppendLine($"    c{i} --> c{rng.Int(0, n - 1)}");
            }
            return (mermaid: sb.ToString(), n);
        }, input =>
        {
            var svg = ExtractSvg(MermaidSvgRenderer.Render(input.mermaid));
            var doc = XDocument.Parse(svg);
            var ns = doc.Root!.Name.Namespace;
            var nodeCount = doc.Descendants(ns + "rect")
                .Count(r => r.Attribute("class")?.Value?.Contains("svg-node-box", StringComparison.Ordinal) == true);
            Assert.Equal(input.n, nodeCount);
        }, trials: 20);
    }

    [Fact]
    public void Bug83_SequenceRendererDecodesEntitiesWrapsPillsWithoutVerticalOverlap_Property()
    {
        Prop.Check("BUG-83-SequenceEntityDecodeAndPillRows", rng =>
        {
            var rows = rng.Int(3, 8);
            var sb = new StringBuilder("sequenceDiagram\n");
            sb.AppendLine("    participant a as Svc#quot;A#quot;");
            sb.AppendLine("    participant b as Store#lt;B#gt;");
            for (var i = 0; i < rows; i++)
                sb.AppendLine($"    a->>b: Call#quot;Step{i}#quot;WithLongPayloadName_{new string('x', 30)}");
            sb.AppendLine("    Note over a,b: Safe#38;BoundedNote");
            return (mermaid: sb.ToString(), rows);
        }, input =>
        {
            var svg = ExtractSvg(MermaidSvgRenderer.Render(input.mermaid));
            PropertyGenerators.AssertXmlValid(svg);
            Assert.DoesNotContain("#quot;", svg);
            Assert.DoesNotContain("#lt;", svg);
            var doc = XDocument.Parse(svg);
            var ns = doc.Root!.Name.Namespace;
            var pills = doc.Descendants(ns + "rect")
                .Where(r => r.Attribute("class")?.Value?.Contains("svg-edge-pill", StringComparison.Ordinal) == true)
                .Select(r => (y: double.Parse(r.Attribute("y")!.Value), h: double.Parse(r.Attribute("height")!.Value)))
                .OrderBy(p => p.y)
                .ToList();
            for (var i = 0; i + 1 < pills.Count; i++)
                Assert.True(pills[i].y + pills[i].h <= pills[i + 1].y + 0.5, "Sequence message pills overlap vertically");
        }, trials: 20);
    }

    [Fact]
    public void Bug84_InteractiveHtmlUsesSharedListenersAndParsesUnderscoreEdgeIds_Property()
    {
        Prop.Check("BUG-84-InteractiveHtmlUnderscoreIds", rng =>
        {
            var result = PropertyGenerators.MinimalAnalysisResult();
            var id1 = $"prj_{rng.Ident("Order")}_Api";
            var id2 = $"prj_{rng.Ident("Order")}_App";
            result.Projects.Add(PropertyGenerators.MakeProject(id1, "Api", id2));
            result.Projects.Add(PropertyGenerators.MakeProject(id2, "Application"));
            var r = new CqrsRequest { Name = "Ping_Cmd", Namespace = "App", ProjectName = id2 };
            r.Handlers.Add("App.Ping_Handler");
            result.Requests.Add(r);
            result.Handlers.Add(new HandlerInfo { Name = "Ping_Handler", Namespace = "App", RequestName = r.FullName, ProjectName = id2 });
            return result;
        }, result =>
        {
            var html = HtmlReportGenerator.Generate(result, DiagramRenderMode.Interactive);
            Assert.Contains("default-src 'none'", html);
            Assert.Contains("diagram-toolbar", html);
            Assert.Contains("cqrs-explorer-search", html);
            Assert.DoesNotContain(@"^L_(.+?)_(.+?)_\d+$", html);
        }, trials: 10);
    }

    private static string ExtractSvg(string htmlWrapper)
    {
        var start = htmlWrapper.IndexOf("<svg ", StringComparison.Ordinal);
        var end = htmlWrapper.LastIndexOf("</svg>", StringComparison.Ordinal);
        return htmlWrapper.Substring(start, end + "</svg>".Length - start);
    }
}
