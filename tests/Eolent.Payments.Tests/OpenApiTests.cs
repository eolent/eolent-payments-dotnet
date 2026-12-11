using System;
using System.IO;
using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Eolent.Architecture;

namespace Eolent.Payments.Tests;

/// <summary>
/// The OpenAPI description of the module, kept in the repository as the golden file <c>openapi/payments.v1.json</c>: a change of the HTTP contract shows in the diff of the pull request that makes it,
/// and the React implementation (eolent-payments-react) generates its types from the file of the matching release. The description is the kernel's (<c>MapEolentOpenApi</c>, which also checks
/// that the manifest's operations match the endpoints) for a host with this module and Invoicing and Parties, which it needs (Invoicing is where the screens find the invoice and the seller of a payment).
/// Run the tests with <c>EOLENT_UPDATE_OPENAPI=1</c> to rewrite the file after changing an endpoint; such a run fails on purpose, so that an update is never mistaken for a check.
/// </summary>
public sealed class OpenApiTests
{
    private static readonly string Golden = Path.Combine(ProjectGraph.FindRoot("Eolent.Payments.sln"), "openapi", "payments.v1.json");

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [Fact]
    public async Task The_description_equals_the_golden_file()
    {
        await using var host = new PaymentsHost();
        var response = await host.Client(PaymentsHost.Admin).GetAsync(new Uri("/openapi/v1.json", UriKind.Relative));
        var body = await response.Content.ReadAsStringAsync();

        // The kernel builds and checks the description on the first request, not at startup, so a manifest whose operations differ from the endpoints fails here (a 500 whose log names the differences), not in the other tests of the host.
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"GET /openapi/v1.json answered {(int)response.StatusCode}: the description failed its checks (most often the operations of module.json differ from the endpoints; run the tests with EOLENT_UPDATE_MANIFESTS=1). {body}");
        var current = JsonNode.Parse(body)!.ToJsonString(Indented).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

        if (Environment.GetEnvironmentVariable("EOLENT_UPDATE_OPENAPI") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Golden)!);
            await File.WriteAllTextAsync(Golden, current);
            Assert.Fail($"{Golden} was rewritten; run the tests again without EOLENT_UPDATE_OPENAPI to check it, and commit the file.");
        }

        Assert.True(File.Exists(Golden), $"{Golden} is missing; run the tests with EOLENT_UPDATE_OPENAPI=1 to write it.");
        var golden = (await File.ReadAllTextAsync(Golden)).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.True(golden == current, "The OpenAPI description of the module differs from openapi/payments.v1.json: an endpoint changed, or EolentKernelVersion, EolentInvoicingVersion or EolentPartiesVersion was raised (the kernel generates the description, and Invoicing and Parties are part of it). Run the tests with EOLENT_UPDATE_OPENAPI=1, review the diff as a change of the contract, and commit the file.");
    }
}
