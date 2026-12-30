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
    private async Task<string> ConfirmedInvoiceAsync(HttpClient client, World world, decimal total = 100m, string currency = "CZK", decimal? rate = null, string? paymentMethod = null, bool paidAtConfirmation = false)
    {
        var (id, tag) = await PostAsync(client, "/api/v1/invoices", new { sellerId = world.Seller, customerCompanyId = world.Customer, issueDate = "2026-11-24", currency, conversionRate = rate, paymentMethod, paidAtConfirmation });
        var line = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/invoices/{id}/lines", new { taxRateId = world.Rate, narration = "Work", lineTotal = total }, Guid.NewGuid().ToString(), tag)), HttpStatusCode.Created);
        await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/invoices/{id}/confirm", null, Guid.NewGuid().ToString(), line.Headers.ETag!.Tag)), HttpStatusCode.OK);

        // The balance comes into being when the outbox delivers the confirmation (P6); a record made before that would race it.
        await WaitAsync(async () => (await client.GetAsync($"/api/v1/payment-balances/{id}")).StatusCode == HttpStatusCode.OK);
        return id;
    }

    /// <summary>Waits until the outbox has delivered what a condition looks for (at least once delivery is asynchronous).</summary>
    private static async Task WaitAsync(Func<Task<bool>> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < until, "The outbox did not deliver in time.");
            await Task.Delay(25);
        }
    }

    private async Task<JsonElement> InvoiceAsync(HttpClient client, string id)
        => await PaymentsHost.ReadAsync(await ExpectAsync(await client.GetAsync($"/api/v1/invoices/{id}"), HttpStatusCode.OK));

    /// <summary>Waits until Invoicing shows the payment state of the version.</summary>
    private async Task<JsonElement> InvoiceAtVersionAsync(HttpClient client, string id, long version)
    {
        JsonElement invoice = default;
        await WaitAsync(async () =>
        {
            invoice = await InvoiceAsync(client, id);
            return invoice.TryGetProperty("paymentStateVersion", out var v) && v.ValueKind == JsonValueKind.Number && v.GetInt64() >= version;
        });
        return invoice;
    }

    private async Task<JsonElement> RecordAsync(HttpClient client, object body, string? key = null, HttpStatusCode status = HttpStatusCode.Created)
        => await PaymentsHost.ReadAsync(await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, "/api/v1/payments", body, key ?? Guid.NewGuid().ToString())), status));

    private static string Now(int minutes = 0) => DateTimeOffset.UtcNow.AddMinutes(minutes).ToString("O");

    [Theory]
    [Trait("requirement", "B4")]
    [Trait("requirement", "B2")]
    [InlineData(0, "paid", 0)]
    [InlineData(121, "overpaid", 0)]
    public async Task A_confirmed_credit_note_in_full_settles_the_invoice_and_money_paid_on_it_shows_as_overpaid(int paid, string state, int outstanding)
    {
        var client = _host.Client(PaymentsHost.Admin);
        var world = await SetUpAsync(client);
        var invoice = await ConfirmedInvoiceAsync(client, world);
        if (paid != 0)
        {
            await RecordAsync(client, new { sellerId = world.Seller, invoiceId = invoice, method = "bankTransfer", paidAt = Now(-60), amount = paid, currency = "CZK" });
        }

        await PostAsync(client, $"/api/v1/sellers/{world.Seller}/series", new { format = "CN{counter:0000}", firstCounter = 1, documentType = "creditNote" }, ifMatch: await SellerTagAsync(client, world.Seller));
        var (note, tag) = await PostAsync(client, $"/api/v1/invoices/{invoice}/credit-notes", new { reason = "Returned", issueDate = "2026-11-25", taxPointDate = "2026-11-25" });
        await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/credit-notes/{note}/confirm", null, Guid.NewGuid().ToString(), tag)), HttpStatusCode.OK);

        JsonElement balance = default;
        await WaitAsync(async () =>
        {
            balance = await PaymentsHost.ReadAsync(await client.GetAsync($"/api/v1/payment-balances/{invoice}"));
            return balance.GetProperty("creditedTotal").GetDecimal() != 0m;
        });
        Assert.Equal((-121m, 0m, (decimal)outstanding, state), (balance.GetProperty("creditedTotal").GetDecimal(), balance.GetProperty("amountDue").GetDecimal(), balance.GetProperty("outstanding").GetDecimal(), balance.GetProperty("state").GetString()));
        var told = await InvoiceAtVersionAsync(client, invoice, balance.GetProperty("version").GetInt64());
        Assert.Equal(("paid", (decimal)paid), (told.GetProperty("paymentState").GetString(), told.GetProperty("paidAmount").GetDecimal()));
    }

    private async Task<string> SellerTagAsync(HttpClient client, string seller)
        => (await ExpectAsync(await client.GetAsync($"/api/v1/sellers/{seller}"), HttpStatusCode.OK)).Headers.ETag!.Tag;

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

        // The detail is the record, with the refunds and the reversal that point at it.
        foreach (var property in body.EnumerateObject())
        {
            Assert.Equal(property.Value.GetRawText(), read.GetProperty(property.Name).GetRawText());
        }

        Assert.Equal(0, read.GetProperty("refunds").GetArrayLength());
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

    private async Task<JsonElement> RefundAsync(HttpClient client, string paymentId, object body, HttpStatusCode status = HttpStatusCode.Created, string? key = null)
        => await PaymentsHost.ReadAsync(await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/payments/{paymentId}/refunds", body, key ?? Guid.NewGuid().ToString())), status));

    private async Task<JsonElement> ReverseAsync(HttpClient client, string paymentId, object body, HttpStatusCode status = HttpStatusCode.Created, string? key = null)
        => await PaymentsHost.ReadAsync(await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/payments/{paymentId}/actions/reverse", body, key ?? Guid.NewGuid().ToString())), status));

    private static string Code(JsonElement problem) => problem.GetProperty("errors")[0].GetProperty("code").GetString()!;

    private async Task<(HttpClient Client, string Seller, string Invoice, string Payment)> PaidInvoiceAsync(decimal paid = 100m)
    {
        var client = _host.Client(PaymentsHost.Admin);
        var world = await SetUpAsync(client);
        var invoice = await ConfirmedInvoiceAsync(client, world);
        var payment = (await RecordAsync(client, new { sellerId = world.Seller, invoiceId = invoice, method = "cash", paidAt = Now(-10), amount = paid, currency = "CZK", locationCode = "shop-1", registerCode = "reg-2" })).GetProperty("id").GetString()!;
        return (client, world.Seller, invoice, payment);
    }

    [Fact]
    [Trait("requirement", "P3")]
    [Trait("requirement", "R4")]
    public async Task A_refund_is_made_with_a_key_has_a_negative_amount_and_the_original_s_currency_invoice_and_seller()
    {
        var (client, seller, invoice, payment) = await PaidInvoiceAsync();
        var refused = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/payments/{payment}/refunds", new { method = "bankTransfer", paidAt = Now(), amount = 10 })), HttpStatusCode.BadRequest);
        Assert.Equal("Idempotency-Key", (await PaymentsHost.ReadAsync(refused)).GetProperty("errors")[0].GetProperty("parameter").GetString());

        var refundBody = new { method = "bankTransfer", paidAt = Now(), amount = 30.5m, note = "returned" };
        var response = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/payments/{payment}/refunds", refundBody, "k-refund")), HttpStatusCode.Created);
        var refund = await PaymentsHost.ReadAsync(response);
        var id = refund.GetProperty("id").GetString();
        Assert.Equal($"/api/v1/payments/{id}", response.Headers.Location!.OriginalString);
        Assert.Equal(("refund", payment, "bankTransfer", "remote", -30.5m, "CZK", -30.5m, seller, invoice), (
            refund.GetProperty("kind").GetString(), refund.GetProperty("originalPaymentId").GetString(), refund.GetProperty("method").GetString(), refund.GetProperty("channel").GetString(),
            refund.GetProperty("amount").GetDecimal(), refund.GetProperty("currency").GetString(), refund.GetProperty("accountingAmount").GetDecimal(), refund.GetProperty("sellerId").GetString(), refund.GetProperty("invoiceId").GetString()));

        // A repeat with the same key returns the first refund and gives back nothing more.
        var repeat = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/payments/{payment}/refunds", refundBody, "k-refund")), HttpStatusCode.Created);
        Assert.Equal(id, (await PaymentsHost.ReadAsync(repeat)).GetProperty("id").GetString());
        Assert.Equal(2, (await PaymentsHost.ReadAsync(await client.GetAsync("/api/v1/payments"))).GetProperty("items").GetArrayLength());
    }

    [Fact]
    [Trait("requirement", "P3")]
    public async Task A_refund_over_what_is_left_a_refund_of_a_refund_and_an_unknown_payment_are_refused()
    {
        var (client, _, _, payment) = await PaidInvoiceAsync();
        Assert.Equal("Payments.Payment.RefundExceedsPayment", Code(await RefundAsync(client, payment, new { method = "bankTransfer", paidAt = Now(), amount = 100.01m }, HttpStatusCode.BadRequest)));
        var refund = (await RefundAsync(client, payment, new { method = "bankTransfer", paidAt = Now(), amount = 100 })).GetProperty("id").GetString()!;
        Assert.Equal("Payments.Payment.RefundExceedsPayment", Code(await RefundAsync(client, payment, new { method = "bankTransfer", paidAt = Now(), amount = 0.01m }, HttpStatusCode.BadRequest)));
        Assert.Equal("Payments.Payment.RefundOfNonPayment", Code(await RefundAsync(client, refund, new { method = "bankTransfer", paidAt = Now(), amount = 1 }, HttpStatusCode.BadRequest)));
        await RefundAsync(client, Guid.NewGuid().ToString(), new { method = "bankTransfer", paidAt = Now(), amount = 1 }, HttpStatusCode.NotFound);
        await RefundAsync(client, "not-a-guid", new { method = "bankTransfer", paidAt = Now(), amount = 1 }, HttpStatusCode.NotFound);
        await RefundAsync(client, payment, new { method = "card", paidAt = Now(), amount = 1 }, HttpStatusCode.BadRequest);
        Assert.Empty(_host.Errors);
    }

    [Fact]
    [Trait("requirement", "P2")]
    [Trait("requirement", "R4")]
    public async Task A_reversal_answers_with_the_reversal_and_takes_the_original_s_method_channel_location_and_register()
    {
        var (client, _, _, payment) = await PaidInvoiceAsync();
        var refused = await ExpectAsync(await client.SendAsync(Request(HttpMethod.Post, $"/api/v1/payments/{payment}/actions/reverse", new { paidAt = Now() })), HttpStatusCode.BadRequest);
        Assert.Equal("Idempotency-Key", (await PaymentsHost.ReadAsync(refused)).GetProperty("errors")[0].GetProperty("parameter").GetString());

        var reverseBody = new { paidAt = Now(), note = "typo" };
        var reversal = await ReverseAsync(client, payment, reverseBody, key: "k-reverse");
        Assert.Equal(("reversal", payment, "cash", "inPerson", "shop-1", "reg-2", -100m, "typo"), (
            reversal.GetProperty("kind").GetString(), reversal.GetProperty("originalPaymentId").GetString(), reversal.GetProperty("method").GetString(), reversal.GetProperty("channel").GetString(),
            reversal.GetProperty("locationCode").GetString(), reversal.GetProperty("registerCode").GetString(), reversal.GetProperty("amount").GetDecimal(), reversal.GetProperty("note").GetString()));
        Assert.Equal(reversal.GetProperty("id").GetString(), (await ReverseAsync(client, payment, reverseBody, key: "k-reverse")).GetProperty("id").GetString());

        Assert.Equal("Payments.Payment.AlreadyReversed", Code(await ReverseAsync(client, payment, new { paidAt = Now() }, HttpStatusCode.BadRequest)));
        Assert.Equal("Payments.Payment.ReversalOfReversal", Code(await ReverseAsync(client, reversal.GetProperty("id").GetString()!, new { paidAt = Now() }, HttpStatusCode.BadRequest)));
        Assert.Equal("Payments.Payment.PaymentReversed", Code(await RefundAsync(client, payment, new { method = "bankTransfer", paidAt = Now(), amount = 1 }, HttpStatusCode.BadRequest)));
        await ReverseAsync(client, Guid.NewGuid().ToString(), new { paidAt = Now() }, HttpStatusCode.NotFound);
        Assert.Empty(_host.Errors);
    }

    [Fact]
    [Trait("requirement", "P2")]
    public async Task A_payment_with_a_refund_that_is_not_reversed_cannot_be_reversed()
    {
        var (client, _, _, payment) = await PaidInvoiceAsync();
        var refund = (await RefundAsync(client, payment, new { method = "bankTransfer", paidAt = Now(), amount = 10 })).GetProperty("id").GetString()!;
        Assert.Equal("Payments.Payment.HasRefunds", Code(await ReverseAsync(client, payment, new { paidAt = Now() }, HttpStatusCode.BadRequest)));
        var reversal = await ReverseAsync(client, refund, new { paidAt = Now() });
        Assert.Equal((10m, "refund"), (reversal.GetProperty("amount").GetDecimal(), (await PaymentsHost.ReadAsync(await client.GetAsync($"/api/v1/payments/{refund}"))).GetProperty("kind").GetString()));
        await ReverseAsync(client, payment, new { paidAt = Now() });
    }

    [Fact]
    [Trait("requirement", "A1")]
    public async Task The_detail_of_a_record_shows_its_refunds_and_its_reversal_and_the_list_does_not()
    {
        var (client, _, _, payment) = await PaidInvoiceAsync();
        var first = (await RefundAsync(client, payment, new { method = "bankTransfer", paidAt = Now(), amount = 10 })).GetProperty("id").GetString()!;
        var second = (await RefundAsync(client, payment, new { method = "bankTransfer", paidAt = Now(), amount = 20 })).GetProperty("id").GetString()!;
        var reversal = (await ReverseAsync(client, first, new { paidAt = Now() })).GetProperty("id").GetString()!;

        var detail = await PaymentsHost.ReadAsync(await client.GetAsync($"/api/v1/payments/{payment}"));
        Assert.Equal([first, second], detail.GetProperty("refunds").EnumerateArray().Select(static r => r.GetProperty("id").GetString()));
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("reversal").ValueKind);
        var refundDetail = await PaymentsHost.ReadAsync(await client.GetAsync($"/api/v1/payments/{first}"));
        Assert.Equal(reversal, refundDetail.GetProperty("reversal").GetProperty("id").GetString());
        Assert.Equal(0, refundDetail.GetProperty("refunds").GetArrayLength());

        var list = await PaymentsHost.ReadAsync(await client.GetAsync("/api/v1/payments?filter[kind]=refund"));
        Assert.Equal(2, list.GetProperty("items").GetArrayLength());
        Assert.False(list.GetProperty("items")[0].TryGetProperty("refunds", out _));
    }

    [Fact]
    [Trait("requirement", "P4")]
    [Trait("requirement", "P5")]
    [Trait("requirement", "B1")]
    [Trait("requirement", "B3")]
    public async Task The_balance_of_an_invoice_follows_its_records_with_a_version_that_grows_and_is_listed_and_filtered()
    {
        var client = _host.Client(PaymentsHost.Admin);
        var world = await SetUpAsync(client);
        var invoice = await ConfirmedInvoiceAsync(client, world, 100m);
        var other = await ConfirmedInvoiceAsync(client, world, 200m);

        async Task<JsonElement> BalanceAsync(string id) => await PaymentsHost.ReadAsync(await ExpectAsync(await client.GetAsync($"/api/v1/payment-balances/{id}"), HttpStatusCode.OK));
        var first = (await RecordAsync(client, new { sellerId = world.Seller, invoiceId = invoice, method = "cash", paidAt = Now(-5), amount = 40, currency = "CZK" })).GetProperty("id").GetString()!;
        var balance = await BalanceAsync(invoice);
        Assert.Equal((invoice, invoice, 121m, 40m, 81m, "partlyPaid", 2L), (balance.GetProperty("id").GetString(), balance.GetProperty("invoiceId").GetString(), balance.GetProperty("grandTotal").GetDecimal(), balance.GetProperty("paidAmount").GetDecimal(),
            balance.GetProperty("outstanding").GetDecimal(), balance.GetProperty("state").GetString(), balance.GetProperty("version").GetInt64()));
        Assert.Equal(("CZK", "20260001"), (balance.GetProperty("currency").GetString(), balance.GetProperty("invoiceNumber").GetString()));

        await RecordAsync(client, new { sellerId = world.Seller, invoiceId = invoice, method = "cash", paidAt = Now(-4), amount = 81, currency = "CZK" });
        balance = await BalanceAsync(invoice);
        Assert.Equal(("paid", 3L, 0m), (balance.GetProperty("state").GetString(), balance.GetProperty("version").GetInt64(), balance.GetProperty("outstanding").GetDecimal()));
        await RecordAsync(client, new { sellerId = world.Seller, invoiceId = invoice, method = "cash", paidAt = Now(-3), amount = 1, currency = "CZK" });
        Assert.Equal(("overpaid", 4L, 122m), ((await BalanceAsync(invoice)).GetProperty("state").GetString(), (await BalanceAsync(invoice)).GetProperty("version").GetInt64(), (await BalanceAsync(invoice)).GetProperty("paidAmount").GetDecimal()));
        await ReverseAsync(client, first, new { paidAt = Now() });
        Assert.Equal(("partlyPaid", 5L, 82m), ((await BalanceAsync(invoice)).GetProperty("state").GetString(), (await BalanceAsync(invoice)).GetProperty("version").GetInt64(), (await BalanceAsync(invoice)).GetProperty("paidAmount").GetDecimal()));

        // P6: an invoice confirmed while the module is installed has its balance from the confirmation: unpaid, version 1. An unknown id is a 404.
        var untouched = await BalanceAsync(other);
        Assert.Equal(("unpaid", 1L, 0m, 242m), (untouched.GetProperty("state").GetString(), untouched.GetProperty("version").GetInt64(), untouched.GetProperty("paidAmount").GetDecimal(), untouched.GetProperty("outstanding").GetDecimal()));
        await ExpectAsync(await client.GetAsync($"/api/v1/payment-balances/{Guid.NewGuid()}"), HttpStatusCode.NotFound);
        await ExpectAsync(await client.GetAsync("/api/v1/payment-balances/not-a-guid"), HttpStatusCode.NotFound);
        var list = await PaymentsHost.ReadAsync(await ExpectAsync(await client.GetAsync("/api/v1/payment-balances?include=totalCount"), HttpStatusCode.OK));
        Assert.Equal(new[] { invoice, other }.Order(), list.GetProperty("items").EnumerateArray().Select(static b => b.GetProperty("invoiceId").GetString()!));
        Assert.Equal([other], (await PaymentsHost.ReadAsync(await client.GetAsync("/api/v1/payment-balances?filter[state]=unpaid"))).GetProperty("items").EnumerateArray().Select(static b => b.GetProperty("invoiceId").GetString()));

        await RecordAsync(client, new { sellerId = world.Seller, invoiceId = other, method = "cash", paidAt = Now(-2), amount = 242, currency = "CZK" });
        var all = await PaymentsHost.ReadAsync(await client.GetAsync("/api/v1/payment-balances"));
        Assert.Equal(2, all.GetProperty("items").GetArrayLength());
        Assert.Equal(new[] { invoice, other }.Order(), all.GetProperty("items").EnumerateArray().Select(static b => b.GetProperty("invoiceId").GetString()!));
        Assert.Equal([other], (await PaymentsHost.ReadAsync(await client.GetAsync("/api/v1/payment-balances?filter[state]=paid"))).GetProperty("items").EnumerateArray().Select(static b => b.GetProperty("invoiceId").GetString()));
        Assert.Equal([invoice], (await PaymentsHost.ReadAsync(await client.GetAsync($"/api/v1/payment-balances?filter[invoiceId]={invoice}"))).GetProperty("items").EnumerateArray().Select(static b => b.GetProperty("invoiceId").GetString()));
        Assert.Equal(0, (await PaymentsHost.ReadAsync(await client.GetAsync("/api/v1/payment-balances?filter[state]=unpaid"))).GetProperty("items").GetArrayLength());

        var page = await PaymentsHost.ReadAsync(await client.GetAsync("/api/v1/payment-balances?limit=1"));
        var cursor = page.GetProperty("nextCursor").GetString();
        Assert.NotNull(cursor);
        var next = await PaymentsHost.ReadAsync(await client.GetAsync($"/api/v1/payment-balances?limit=1&cursor={Uri.EscapeDataString(cursor)}"));
        Assert.Equal(JsonValueKind.Null, next.TryGetProperty("nextCursor", out var more) ? more.ValueKind : JsonValueKind.Null);
        Assert.NotEqual(page.GetProperty("items")[0].GetProperty("invoiceId").GetString(), next.GetProperty("items")[0].GetProperty("invoiceId").GetString());
        Assert.Empty(_host.Errors);
    }

    [Fact]
    [Trait("requirement", "B2")]
    [Trait("requirement", "P6")]
    public async Task Invoicing_is_told_the_paid_state_at_confirmation_and_after_every_change_with_the_version_and_overpaid_is_sent_as_paid()
    {
        var client = _host.Client(PaymentsHost.Admin);
        var world = await SetUpAsync(client);
        var invoice = await ConfirmedInvoiceAsync(client, world, 100m);

        var shown = await InvoiceAtVersionAsync(client, invoice, 1);
        Assert.Equal(("unpaid", 0m, 1L), (shown.GetProperty("paymentState").GetString(), shown.GetProperty("paidAmount").GetDecimal(), shown.GetProperty("paymentStateVersion").GetInt64()));

        await RecordAsync(client, new { sellerId = world.Seller, invoiceId = invoice, method = "cash", paidAt = Now(-5), amount = 21, currency = "CZK" });
        shown = await InvoiceAtVersionAsync(client, invoice, 2);
        Assert.Equal(("partlyPaid", 21m, 2L), (shown.GetProperty("paymentState").GetString(), shown.GetProperty("paidAmount").GetDecimal(), shown.GetProperty("paymentStateVersion").GetInt64()));

        await RecordAsync(client, new { sellerId = world.Seller, invoiceId = invoice, method = "cash", paidAt = Now(-4), amount = 105, currency = "CZK" });
        shown = await InvoiceAtVersionAsync(client, invoice, 3);
        Assert.Equal(("paid", 126m, 3L), (shown.GetProperty("paymentState").GetString(), shown.GetProperty("paidAmount").GetDecimal(), shown.GetProperty("paymentStateVersion").GetInt64()));
        Assert.Empty(_host.Errors);
    }

    [Fact]
    [Trait("requirement", "P7")]
    [Trait("requirement", "B2")]
    public async Task An_invoice_confirmed_paid_at_confirmation_gets_one_in_person_payment_of_the_grand_total_and_a_paid_balance_and_invoice()
    {
        var client = _host.Client(PaymentsHost.Admin);
        var world = await SetUpAsync(client);
        var before = DateTimeOffset.UtcNow.AddSeconds(-5);
        var invoice = await ConfirmedInvoiceAsync(client, world, 100m, paymentMethod: "card", paidAtConfirmation: true);

        var list = await PaymentsHost.ReadAsync(await ExpectAsync(await client.GetAsync($"/api/v1/payments?filter[invoiceId]={invoice}"), HttpStatusCode.OK));
        var payment = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal(("payment", "card", "inPerson", 121m, "CZK", true), (payment.GetProperty("kind").GetString(), payment.GetProperty("method").GetString(), payment.GetProperty("channel").GetString(), payment.GetProperty("amount").GetDecimal(),
            payment.GetProperty("currency").GetString(), payment.GetProperty("recordedAtConfirmation").GetBoolean()));
        Assert.InRange(payment.GetProperty("paidAt").GetDateTimeOffset(), before, DateTimeOffset.UtcNow.AddSeconds(5));
        var balance = await PaymentsHost.ReadAsync(await ExpectAsync(await client.GetAsync($"/api/v1/payment-balances/{invoice}"), HttpStatusCode.OK));
        Assert.Equal(("paid", 121m, 1L), (balance.GetProperty("state").GetString(), balance.GetProperty("paidAmount").GetDecimal(), balance.GetProperty("version").GetInt64()));

        var shown = await InvoiceAtVersionAsync(client, invoice, 1);
        Assert.Equal(("paid", 121m), (shown.GetProperty("paymentState").GetString(), shown.GetProperty("paidAmount").GetDecimal()));
        Assert.Empty(_host.Errors);
    }

    [Fact]
    [Trait("requirement", "P6")]
    public async Task A_payment_without_an_invoice_makes_no_balance()
    {
        var client = _host.Client(PaymentsHost.Admin);
        var world = await SetUpAsync(client);
        await RecordAsync(client, new { sellerId = world.Seller, method = "cash", paidAt = Now(), amount = 5, currency = "CZK" });
        Assert.Empty((await PaymentsHost.ReadAsync(await client.GetAsync("/api/v1/payment-balances"))).GetProperty("items").EnumerateArray());
    }

    [Fact]
    [Trait("requirement", "X2")]
    public async Task Permissions_decide_who_refunds_who_reverses_and_who_reads_balances()
    {
        var (admin, _, invoice, payment) = await PaidInvoiceAsync();
        object Refund() => new { method = "bankTransfer", paidAt = Now(), amount = 1 };
        await RefundAsync(_host.Client(PaymentsHost.Recorder), payment, Refund(), HttpStatusCode.Forbidden);
        await RefundAsync(_host.Client(PaymentsHost.Reverser), payment, Refund(), HttpStatusCode.Forbidden);
        await RefundAsync(_host.Client(PaymentsHost.Outsider), payment, Refund(), HttpStatusCode.Forbidden);
        await ReverseAsync(_host.Client(PaymentsHost.Recorder), payment, new { paidAt = Now() }, HttpStatusCode.Forbidden);
        await ReverseAsync(_host.Client(PaymentsHost.Refunder), payment, new { paidAt = Now() }, HttpStatusCode.Forbidden);
        await RefundAsync(_host.Client(PaymentsHost.Refunder), payment, Refund());

        var reverser = _host.Client(PaymentsHost.Reverser);
        var refundId = (await PaymentsHost.ReadAsync(await admin.GetAsync($"/api/v1/payments/{payment}"))).GetProperty("refunds")[0].GetProperty("id").GetString()!;
        await ReverseAsync(reverser, refundId, new { paidAt = Now() });

        await ExpectAsync(await _host.Client(PaymentsHost.Reader).GetAsync($"/api/v1/payment-balances/{invoice}"), HttpStatusCode.OK);
        await ExpectAsync(await _host.Client(PaymentsHost.Reader).GetAsync("/api/v1/payment-balances"), HttpStatusCode.OK);
        await ExpectAsync(await _host.Client(PaymentsHost.Outsider).GetAsync($"/api/v1/payment-balances/{invoice}"), HttpStatusCode.Forbidden);
        await ExpectAsync(await _host.Client(PaymentsHost.Outsider).GetAsync("/api/v1/payment-balances"), HttpStatusCode.Forbidden);

        // Another tenant sees no balance and cannot refund or reverse the record of this one.
        var stranger = _host.Client(ConformanceFixture.UserB.Subject, ConformanceFixture.TenantB);
        await ExpectAsync(await stranger.GetAsync($"/api/v1/payment-balances/{invoice}"), HttpStatusCode.NotFound);
        Assert.Empty((await PaymentsHost.ReadAsync(await stranger.GetAsync("/api/v1/payment-balances"))).GetProperty("items").EnumerateArray());
        await RefundAsync(stranger, payment, Refund(), HttpStatusCode.NotFound);
        await ReverseAsync(stranger, payment, new { paidAt = Now() }, HttpStatusCode.NotFound);
        Assert.Empty(_host.Errors);
    }
}
