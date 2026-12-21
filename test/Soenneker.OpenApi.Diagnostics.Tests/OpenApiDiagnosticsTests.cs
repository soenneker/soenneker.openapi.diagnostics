using System.Collections.Generic;
using Microsoft.OpenApi;
using Soenneker.OpenApi.Diagnostics.Analyzers;
using AwesomeAssertions;
using Soenneker.Tests.HostedUnit;
using System.Linq;
using System.Threading.Tasks;
using Soenneker.OpenApi.Diagnostics.Abstract;
using Soenneker.OpenApi.Diagnostics.Models;
using System.Threading;

namespace Soenneker.OpenApi.Diagnostics.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public sealed class OpenApiDiagnosticsTests : HostedUnitTest
{
    private readonly IOpenApiDiagnostics _util;

    public OpenApiDiagnosticsTests(Host host) : base(host)
    {
        _util = Resolve<IOpenApiDiagnostics>(true);
    }

    [Test]
    public async Task Enum_diagnostics_keep_nested_and_sibling_paths()
    {
        const string json = """
            {"openapi":"3.0.3","info":{"title":"test","version":"1"},"paths":{},"components":{"schemas":{
                "Item":{"type":"object","properties":{
                    "tags":{"type":"array","items":{"type":"string","enum":["only"]}},
                    "enabled":{"type":"boolean","enum":[true,false]}
                }},
                "Status":{"type":"string","enum":["active"]}
            }}}
            """;
        var issues = new List<OpenApiDiagnosticIssue>();
        await new EnumAnalyzer().AnalyzeEnums(OpenApiDocument.Parse(json).Document!, issues);
        issues.Select(issue => issue.Location).Should().Equal(
            "components.schemas.Item.tags.items.enum",
            "components.schemas.Item.enabled.enum",
            "components.schemas.Status.enum");
    }

    [Test]
    public void Default()
    {

    }

    [Test]
    public async ValueTask Analyze_returns_client_generation_issues_for_json(CancellationToken cancellationToken)
    {
        const string json = """
                            {
                              "openapi": "3.0.3",
                              "info": { "title": "Example", "version": "1.0" },
                              "paths": {
                                "/items": {
                                  "get": { "responses": { "200": { "description": "OK" } } }
                                }
                              }
                            }
                            """;

        List<OpenApiDiagnosticIssue> issues = await _util.Analyze(json);

        issues.Any(issue => issue.Code == "MISSING_OPERATION_ID").Should().BeTrue();
    }
}

