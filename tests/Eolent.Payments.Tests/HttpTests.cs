using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Eolent.Kernel.Testing;

namespace Eolent.Payments.Tests;

/// <summary>
/// What the Payments endpoints do over HTTP in the real pipeline, with the real Invoicing and Parties modules behind the invoice and the seller: recording (R1 to R4, P1, H1, H2), reading and listing (A1),
/// permissions and the tenant boundary (X2).
/// </summary>
public sealed class HttpTests : IDisposable
{
    private readonly PaymentsHost _host = new();

    public void Dispose() => _host.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private static HttpRequestMessage Request(HttpMethod method, string url, object? body = null, string? key = null, string? ifMatch = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = PaymentsHost.Json(body);
        }

        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return request;
    }

    private async Task<HttpResponseMessage> ExpectAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.True(response.StatusCode == status, $"{(int)response.StatusCode} instead of {(int)status}: {await response.Content.ReadAsStringAsync()} {string.Join(Environment.NewLine, _host.Errors)}");
        return response;
    }

    private async Task<(string Id, string ETag)> PostAsync(HttpClient client, string url, object? body, HttpStatusCode status = HttpStatusCode.Created, string? ifMatch = null)
    {
        var response = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, url, body, Guid.NewGuid().ToString(), ifMatch)), status);
        return ((await PaymentsHost.ReadAsync(response)).GetProperty("id").GetString()!, response.Headers.ETag?.Tag ?? string.Empty);
    }

    private sealed record World(string Seller, string Customer, string Rate);

    private async Task<World> SetUpAsync(HttpClient client, string registration = "11111111", string rateName = "Standard")
    {
        var sellerCompany = (await PostAsync(client, "/api/v1/companies", new { name = "Seller Ltd", kind = "legalEntity", country = "CZ", registrationNumber = registration })).Id;
        var customer = (await PostAsync(client, "/api/v1/companies", new { name = "Customer Ltd", kind = "legalEntity" })).Id;
        var (seller, tag) = await PostAsync(client, "/api/v1/sellers", new { companyId = sellerCompany, defaultCurrency = "CZK", defaultPaymentTermDays = 14 });
        await PostAsync(client, $"/api/v1/sellers/{seller}/series", new { format = "{yyyy}{counter:0000}", firstCounter = 1 }, ifMatch: tag);
        var rate = (await PostAsync(client, "/api/v1/tax-rates", new { name = rateName, ratePercent = 21 })).Id;
        return new World(seller, customer, rate);
    }

    /// <summary>A confirmed invoice with one line of <paramref name="total"/> (VAT 21 % on top), in <paramref name="currency"/>.</summary>
    private async Task<string> ConfirmedInvoiceAsync(HttpClient client, World world, decimal total = 100m, string currency = "CZK", decimal? rate = null)
    {
        var (id, tag) = await PostAsync(client, "/api/v1/invoices", new { sellerId = world.Seller, customerCompanyId = world.Customer, issueDate = "2026-11-24", currency, conversionRate = rate });
        var line = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/invoices/{id}/lines", new { taxRateId = world.Rate, narration = "Work", lineTotal = total }, Guid.NewGuid().ToString(), tag)), HttpStatusCode.Created);
        await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/invoices/{id}/confirm", null, Guid.NewGuid().ToString(), line.Headers.ETag!.Tag)), HttpStatusCode.OK);
        return id;
    }

    private async Task<JsonElement> RecordAsync(HttpClient client, object body, string? key = null, HttpStatusCode status = HttpStatusCode.Created)
        => await PaymentsHost.ReadAsync(await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, "/api/v1/payments", body, key ?? Guid.NewGuid().ToString())), status));

    private static string Now(int minutes = 0) => DateTimeOffset.UtcNow.AddMinutes(minutes).ToString("O");

    [Fact]
    [Trait("requirement", "R1")]
    [Trait("requirement", "P1")]
    public async Task A_payment_is_recorded_for_a_confirmed_invoice_and_read_back_with_its_location()
    {
        var client = _host.Client(PaymentsHost.Admin);
        var world = await SetUpAsync(client);
        var invoice = await ConfirmedInvoiceAsync(client, world);

        var response = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, "/api/v1/payments", new { sellerId = world.Seller, invoiceId = invoice, method = "bankTransfer", paidAt = Now(-60), amount = 60.5m, currency = "CZK", receiptNumber = "R-1" }, "k-record")), HttpStatusCode.Created);
        var body = await PaymentsHost.ReadAsync(response);
        var id = body.GetProperty("id").GetString()!;
        Assert.Equal($"/api/v1/payments/{id}", response.Headers.Location!.OriginalString);
        Assert.Equal(("payment", "bankTransfer", "remote", 60.5m, "CZK", 60.5m, "CZK", "20260001", false), (
            body.GetProperty("kind").GetString(), body.GetProperty("method").GetString(), body.GetProperty("channel").GetString(), body.GetProperty("amount").GetDecimal(), body.GetProperty("currency").GetString(),
            body.GetProperty("accountingAmount").GetDecimal(), body.GetProperty("accountingCurrency").GetString(), body.GetProperty("invoiceNumber").GetString(), body.GetProperty("recordedAtConfirmation").GetBoolean()));
        Assert.Equal(invoice, body.GetProperty("invoiceId").GetString());
        Assert.Equal(PaymentsHost.Admin.ToString(), body.GetProperty("recordedBy").GetString());
        Assert.Equal(body.GetProperty("recordedAt").GetString(), body.GetProperty("createdAt").GetString());

        var read = await PaymentsHost.ReadAsync(await ExpectAsync(await client.GetAsync($"/api/v1/payments/{id}"), HttpStatusCode.OK));
        Assert.Equal(body.GetRawText(), read.GetRawText());
    }

    [Fact]
    [Trait("requirement", "P1")]
    public async Task A_draft_another_sellers_invoice_a_wrong_currency_and_an_unknown_invoice_are_refused()
    {
        var client = _host.Client(PaymentsHost.Admin);
        var world = await SetUpAsync(client);
        var other = await SetUpAsync(client, "22222222", "Second");
        var (draft, _) = await PostAsync(client, "/api/v1/invoices", new { sellerId = world.Seller, customerCompanyId = world.Customer, issueDate = "2026-11-24" });
        var confirmed = await ConfirmedInvoiceAsync(client, world);

        async Task<string> CodeAsync(object body)
        {
            var problem = await RecordAsync(client, body, status: HttpStatusCode.BadRequest);
            return problem.GetProperty("errors")[0].GetProperty("code").GetString()!;
        }

        Assert.Equal("Payments.Payment.InvoiceNotConfirmed", await CodeAsync(new { sellerId = world.Seller, invoiceId = draft, method = "cash", paidAt = Now(), amount = 10, currency = "CZK" }));
        Assert.Equal("Payments.Payment.InvoiceNotConfirmed", await CodeAsync(new { sellerId = world.Seller, invoiceId = Guid.NewGuid(), method = "cash", paidAt = Now(), amount = 10, currency = "CZK" }));
        Assert.Equal("Payments.Payment.SellerMismatch", await CodeAsync(new { sellerId = other.Seller, invoiceId = confirmed, method = "cash", paidAt = Now(), amount = 10, currency = "CZK" }));
        Assert.Equal("Payments.Payment.CurrencyMismatch", await CodeAsync(new { sellerId = world.Seller, invoiceId = confirmed, method = "cash", paidAt = Now(), amount = 10, currency = "EUR" }));
        Assert.Empty((await PaymentsHost.ReadAsync(await client.GetAsync("/api/v1/payments"))).GetProperty("items").EnumerateArray());
    }

    [Fact]
    [Trait("requirement", "R1")]
    public async Task A_payment_without_an_invoice_needs_an_existing_seller_and_a_valid_amount()
    {
        var client = _host.Client(PaymentsHost.Admin);
        var world = await SetUpAsync(client);
        var ok = await RecordAsync(client, new { sellerId = world.Seller, method = "cash", paidAt = Now(), amount = 5, currency = "CZK", locationCode = "L1", registerCode = "K2" });
        Assert.Equal((JsonValueKind.Null, "L1", "K2"), (ok.TryGetProperty("invoiceId", out var invoice) ? invoice.ValueKind : JsonValueKind.Null, ok.GetProperty("locationCode").GetString(), ok.GetProperty("registerCode").GetString()));

        await RecordAsync(client, new { sellerId = Guid.NewGuid(), method = "cash", paidAt = Now(), amount = 5, currency = "CZK" }, status: HttpStatusCode.BadRequest);
        await RecordAsync(client, new { sellerId = world.Seller, method = "cash", paidAt = Now(), amount = 0, currency = "CZK" }, status: HttpStatusCode.BadRequest);
        await RecordAsync(client, new { sellerId = world.Seller, method = "cash", paidAt = Now(), amount = 1.005m, currency = "CZK" }, status: HttpStatusCode.BadRequest);
        await RecordAsync(client, new { sellerId = world.Seller, method = "gold", paidAt = Now(), amount = 1, currency = "CZK" }, status: HttpStatusCode.BadRequest);
    }

    [Fact]
    [Trait("requirement", "R2")]
    public async Task PaidAt_is_given_with_any_offset_returned_in_UTC_and_never_more_than_five_minutes_ahead()
    {
        var client = _host.Client(PaymentsHost.Admin);
        var world = await SetUpAsync(client);
        object Body(string paidAt) => new { sellerId = world.Seller, method = "cash", paidAt, amount = 5, currency = "CZK" };

        var past = await RecordAsync(client, Body("2026-03-01T10:30:00+02:00"));
        var paid = past.GetProperty("paidAt").GetDateTimeOffset();
        Assert.Equal((new DateTimeOffset(2026, 3, 1, 8, 30, 0, TimeSpan.Zero), TimeSpan.Zero), (paid, paid.Offset));
        var soon = await RecordAsync(client, Body(DateTimeOffset.UtcNow.AddMinutes(4).ToOffset(TimeSpan.FromHours(-5)).ToString("O")));
        Assert.Equal(TimeSpan.Zero, soon.GetProperty("paidAt").GetDateTimeOffset().Offset);

        var refused = await RecordAsync(client, Body(Now(6)), status: HttpStatusCode.BadRequest);
        Assert.Equal("Payments.Payment.PaidAtInFuture", refused.GetProperty("errors")[0].GetProperty("code").GetString());
    }

    [Fact]
    [Trait("requirement", "R3")]
    public async Task The_accounting_amount_of_a_payment_for_a_foreign_currency_invoice_uses_its_rate()
    {
        var client = _host.Client(PaymentsHost.Admin);
        var world = await SetUpAsync(client);
        var invoice = await ConfirmedInvoiceAsync(client, world, currency: "EUR", rate: 24.5m);
        var payment = await RecordAsync(client, new { sellerId = world.Seller, invoiceId = invoice, method = "card", channel = "inPerson", paidAt = Now(), amount = 0.01m, currency = "EUR" });
        Assert.Equal((0.01m, "EUR", 0.25m, "CZK"), (payment.GetProperty("amount").GetDecimal(), payment.GetProperty("currency").GetString(), payment.GetProperty("accountingAmount").GetDecimal(), payment.GetProperty("accountingCurrency").GetString()));
    }

    [Fact]
    [Trait("requirement", "R4")]
    public async Task A_repeat_with_the_same_key_returns_the_first_record_and_creates_nothing()
    {
        var client = _host.Client(PaymentsHost.Admin);
        var world = await SetUpAsync(client);
        var body = new { sellerId = world.Seller, method = "cash", paidAt = "2026-03-01T10:30:00Z", amount = 5, currency = "CZK" };
        var first = await RecordAsync(client, body, "same-key");
        var again = await RecordAsync(client, body, "same-key");
        Assert.Equal(first.GetProperty("id").GetString(), again.GetProperty("id").GetString());
        Assert.Single((await PaymentsHost.ReadAsync(await client.GetAsync("/api/v1/payments"))).GetProperty("items").EnumerateArray());
    }

    [Fact]
    [Trait("requirement", "R4")]
    public async Task The_same_key_with_another_body_and_a_request_without_a_key_are_refused()
    {
        var client = _host.Client(PaymentsHost.Admin);
        var world = await SetUpAsync(client);
        await RecordAsync(client, new { sellerId = world.Seller, method = "cash", paidAt = "2026-03-01T10:30:00Z", amount = 5, currency = "CZK" }, "reused");
        await RecordAsync(client, new { sellerId = world.Seller, method = "cash", paidAt = "2026-03-01T10:30:00Z", amount = 6, currency = "CZK" }, "reused", HttpStatusCode.UnprocessableEntity);

        var withoutKey = new HttpRequestMessage(HttpMethod.Post, "/api/v1/payments") { Content = PaymentsHost.Json(new { sellerId = world.Seller, method = "cash", paidAt = Now(), amount = 5, currency = "CZK" }) };
        var problem = await PaymentsHost.ReadAsync(await ExpectAsync(await client.SendAsync(withoutKey), HttpStatusCode.BadRequest));
        Assert.Equal("Idempotency-Key", problem.GetProperty("errors")[0].GetProperty("parameter").GetString());
        Assert.Single((await PaymentsHost.ReadAsync(await client.GetAsync("/api/v1/payments"))).GetProperty("items").EnumerateArray());
    }

    [Fact]
    [Trait("requirement", "H1")]
    [Trait("requirement", "H2")]
    public async Task The_channel_comes_from_the_default_of_the_method_and_the_tenant_can_change_it()
    {
        var client = _host.Client(PaymentsHost.Admin);
        var world = await SetUpAsync(client);
        object Body(string method, string? channel = null) => new { sellerId = world.Seller, method, channel, paidAt = Now(), amount = 5, currency = "CZK" };

        Assert.Equal("inPerson", (await RecordAsync(client, Body("cash"))).GetProperty("channel").GetString());
        Assert.Equal("remote", (await RecordAsync(client, Body("bankTransfer"))).GetProperty("channel").GetString());
        var refused = await RecordAsync(client, Body("card"), status: HttpStatusCode.BadRequest);
        Assert.Equal("Payments.Payment.ChannelRequired", refused.GetProperty("errors")[0].GetProperty("code").GetString());
        Assert.Equal("postalCollection", (await RecordAsync(client, Body("cashOnDelivery", "postalCollection"))).GetProperty("channel").GetString());

        // The tenant changes a default, mistypes another and removes a third.
        await _host.SetDefaultChannelAsync("Card", "inPerson");
        await _host.SetDefaultChannelAsync("Cash", "banana");
        await _host.SetDefaultChannelAsync("BankTransfer", "none");
        Assert.Equal("inPerson", (await RecordAsync(client, Body("card"))).GetProperty("channel").GetString());
        await RecordAsync(client, Body("cash"), status: HttpStatusCode.BadRequest);
        await RecordAsync(client, Body("bankTransfer"), status: HttpStatusCode.BadRequest);
    }

    [Fact]
    [Trait("requirement", "A1")]
    public async Task Payments_are_listed_newest_first_filtered_and_paged_and_one_is_read_by_id()
    {
        var client = _host.Client(PaymentsHost.Admin);
        var world = await SetUpAsync(client);
        var other = await SetUpAsync(client, "22222222", "Second");
        var invoice = await ConfirmedInvoiceAsync(client, world);
        var days = new[] { "2026-03-01", "2026-03-02", "2026-03-03", "2026-03-04" };
        var ids = new List<string>();
        foreach (var (day, i) in days.Select((d, i) => (d, i)))
        {
            ids.Add((await RecordAsync(client, new { sellerId = world.Seller, invoiceId = i == 0 ? invoice : (string?)null, method = i % 2 == 0 ? "cash" : "bankTransfer", paidAt = day + "T12:00:00Z", amount = 10 + i, currency = "CZK" })).GetProperty("id").GetString()!);
        }

        ids.Add((await RecordAsync(client, new { sellerId = other.Seller, method = "card", channel = "remote", paidAt = "2026-03-05T12:00:00Z", amount = 1, currency = "CZK" })).GetProperty("id").GetString()!);

        async Task<JsonElement> ListAsync(string query) => await PaymentsHost.ReadAsync(await ExpectAsync(await client.GetAsync("/api/v1/payments" + query), HttpStatusCode.OK));
        static IEnumerable<string> Ids(JsonElement page) => page.GetProperty("items").EnumerateArray().Select(static p => p.GetProperty("id").GetString()!);

        Assert.Equal(Enumerable.Reverse(ids), Ids(await ListAsync(string.Empty)));
        Assert.Equal(ids, Ids(await ListAsync("?sort=paidAt")));
        Assert.Equal(new[] { ids[3], ids[2], ids[1], ids[0] }, Ids(await ListAsync($"?filter[sellerId]={world.Seller}")));
        Assert.Equal([ids[0]], Ids(await ListAsync($"?filter[invoiceId]={invoice}")));
        Assert.Equal([ids[4]], Ids(await ListAsync("?filter[method]=card")));
        Assert.Equal([ids[4]], Ids(await ListAsync("?filter[channel]=remote&filter[kind]=payment&filter[method]=card")));
        Assert.Equal(new[] { ids[3], ids[2] }, Ids(await ListAsync("?filter[paidAt][gte]=2026-03-03T00:00:00Z&filter[paidAt][lt]=2026-03-05T00:00:00Z")));
        Assert.Equal(new[] { ids[2] }, Ids(await ListAsync("?filter[paidAt][gt]=2026-03-02T12:00:00Z&filter[paidAt][lte]=2026-03-03T12:00:00Z")));

        var first = await ListAsync("?limit=2&includeTotal=true");
        Assert.Equal(5, first.GetProperty("totalCount").GetInt32());
        var second = await ListAsync("?limit=2&cursor=" + Uri.EscapeDataString(first.GetProperty("nextCursor").GetString()!));
        var third = await ListAsync("?limit=2&cursor=" + Uri.EscapeDataString(second.GetProperty("nextCursor").GetString()!));
        Assert.Equal(Enumerable.Reverse(ids), Ids(first).Concat(Ids(second)).Concat(Ids(third)));
        Assert.True(third.GetProperty("nextCursor").ValueKind is JsonValueKind.Null || !third.TryGetProperty("nextCursor", out _));

        await ExpectAsync(await client.GetAsync("/api/v1/payments?filter[amount]=1"), HttpStatusCode.BadRequest);
        await ExpectAsync(await client.GetAsync("/api/v1/payments?sort=amount"), HttpStatusCode.BadRequest);
        await ExpectAsync(await client.GetAsync("/api/v1/payments/" + Guid.NewGuid()), HttpStatusCode.NotFound);
        await ExpectAsync(await client.GetAsync("/api/v1/payments/not-an-id"), HttpStatusCode.NotFound);
    }

    [Fact]
    [Trait("requirement", "X2")]
    public async Task Permissions_decide_who_records_and_who_reads()
    {
        var admin = _host.Client(PaymentsHost.Admin);
        var world = await SetUpAsync(admin);
        object Body() => new { sellerId = world.Seller, method = "cash", paidAt = Now(), amount = 5, currency = "CZK" };
        await ExpectAsync(await _host.Client(PaymentsHost.Reader).SendAsync(Request(HttpMethod.Post, "/api/v1/payments", Body(), "r1")), HttpStatusCode.Forbidden);
        await ExpectAsync(await _host.Client(PaymentsHost.Outsider).SendAsync(Request(HttpMethod.Post, "/api/v1/payments", Body(), "o1")), HttpStatusCode.Forbidden);
        var id = (await RecordAsync(_host.Client(PaymentsHost.Recorder), Body())).GetProperty("id").GetString();

        var reader = _host.Client(PaymentsHost.Reader);
        await ExpectAsync(await reader.GetAsync("/api/v1/payments"), HttpStatusCode.OK);
        await ExpectAsync(await reader.GetAsync($"/api/v1/payments/{id}"), HttpStatusCode.OK);
        var outsider = _host.Client(PaymentsHost.Outsider);
        await ExpectAsync(await outsider.GetAsync("/api/v1/payments"), HttpStatusCode.Forbidden);
        await ExpectAsync(await outsider.GetAsync($"/api/v1/payments/{id}"), HttpStatusCode.Forbidden);
        Assert.Empty(_host.Errors);
    }

    [Fact]
    [Trait("requirement", "X2")]
    public async Task Another_tenant_sees_none_of_the_payments_and_cannot_pay_an_invoice_of_this_one()
    {
        var admin = _host.Client(PaymentsHost.Admin);
        var world = await SetUpAsync(admin);
        var invoice = await ConfirmedInvoiceAsync(admin, world);
        var id = (await RecordAsync(admin, new { sellerId = world.Seller, invoiceId = invoice, method = "cash", paidAt = Now(), amount = 5, currency = "CZK" })).GetProperty("id").GetString();

        var stranger = _host.Client(ConformanceFixture.UserB.Subject, ConformanceFixture.TenantB);
        await ExpectAsync(await stranger.GetAsync($"/api/v1/payments/{id}"), HttpStatusCode.NotFound);
        Assert.Empty((await PaymentsHost.ReadAsync(await ExpectAsync(await stranger.GetAsync("/api/v1/payments"), HttpStatusCode.OK))).GetProperty("items").EnumerateArray());
        await RecordAsync(stranger, new { sellerId = world.Seller, invoiceId = invoice, method = "cash", paidAt = Now(), amount = 5, currency = "CZK" }, status: HttpStatusCode.BadRequest);
        await RecordAsync(stranger, new { sellerId = world.Seller, method = "cash", paidAt = Now(), amount = 5, currency = "CZK" }, status: HttpStatusCode.BadRequest);
    }
}
