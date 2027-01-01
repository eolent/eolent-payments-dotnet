using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Invoicing.Api;
using Eolent.Invoicing.Application;
using Eolent.Invoicing.Domain;
using Eolent.Invoicing.Load;
using Eolent.Kernel.Authorization;
using Eolent.Kernel.Data;
using Eolent.Kernel.Data.PostgreSql;
using Eolent.Kernel.Data.SqlServer;
using Eolent.Kernel.Load;
using Eolent.Kernel.Modules;
using Eolent.Kernel.Tenants;
using Eolent.Kernel.Testing.Data.PostgreSql;
using Eolent.Parties.Api;
using Eolent.Parties.Domain;
using Eolent.Parties.Load;
using Eolent.Payments.Api;
using Eolent.Payments.Domain;
using Eolent.Payments.Load;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Eolent.Payments.Tests;

/// <summary>From an old database of an invented schema to finished documents: Parties, Invoicing and Payments loaded by one program (hub spec/load.md), on each target database.</summary>
public abstract class LoadContract : IAsyncLifetime, IAsyncDisposable
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly LoadKey Key = LoadKey.FromBase64("ZW9sZW50LWNvbmZvcm1hbmNlLWxvYWQta2V5LTAwMDE=");

    private const string OldSchema = """
        create table firm (id int primary key, name text not null, reg_no text, vat_no text, street text, city text);
        create table worker (id int primary key, firm_id int not null, first_name text not null, last_name text not null, mail text, since date not null);
        create table shop (id int primary key, firm_id int not null, account text);
        create table vat_rate (id int primary key, label text not null, percent numeric(5,2) not null);
        create table bill (id int primary key, shop_id int not null, firm_id int not null, no text not null, issued date not null, due date not null, currency text not null,
          net numeric(12,2) not null, total numeric(12,2) not null, known boolean, printed_name text, printed_address text, printed_vat_no text, printed_shop_name text, paid boolean not null, paid_on date, method text);
        create table bill_line (id int primary key, bill_id int not null, pos int not null, label text not null, quantity numeric(10,3) not null, net numeric(12,2) not null, rate_id int not null);
        create table credit (id int primary key, shop_id int not null, bill_id int not null, no text not null, reason text not null, issued date not null, currency text not null, net numeric(12,2) not null, total numeric(12,2) not null);
        create table money (id int primary key, bill_id int not null, amount numeric(12,2) not null, received date, how text, receipt text);

        insert into firm values (1, 'Corner Shop', '1001', 'CZ1001', 'Long 1', 'Brno'), (2, 'River Bakery today', '2002', 'CZ2002', 'New 2', 'Praha'), (3, 'Hill Farm', '3003', null, 'Field 3', 'Zlin');
        insert into worker values (1, 2, 'Jana', 'Novak', 'jana@example.com', '2020-01-01');
        insert into shop values (1, 1, '19-2000145399/0800');
        insert into vat_rate values (1, 'Basic', 21), (2, 'Reduced', 12);
        insert into bill (id, shop_id, firm_id, no, issued, due, currency, net, total, printed_name, printed_address, printed_vat_no, printed_shop_name, paid, paid_on, method) values
          (1, 1, 2, '20240001', '2024-03-05', '2024-03-19', 'CZK', 300, 354, 'River Bakery as printed', 'Old 7, Olomouc', 'CZ-OLD-2', 'Corner Shop as printed', true, '2024-03-18', 'bankTransfer'),
          (2, 1, 3, '20240002', '2024-06-01', '2024-06-15', 'CZK', 100, 121, null, null, null, null, true, '2024-06-10', 'cash'),
          (3, 1, 2, '20250001', '2025-01-10', '2025-01-24', 'CZK', 200, 242, null, null, null, null, true, null, null),
          (4, 1, 3, '20250002', '2025-02-01', '2025-02-15', 'CZK', 50, 60.5, null, null, null, null, false, null, null),
          (5, 1, 3, '20250003', '2025-03-01', '2025-03-15', 'CZK', 100, 121, null, null, null, null, false, null, null),
          (6, 1, 3, '20250004', '2025-03-02', '2025-03-16', 'CZK', 100, 121, null, null, null, null, false, null, null);
        update bill set known = false where id = 6;
        insert into bill_line values (1, 1, 1, 'Flour', 10, 200, 1), (2, 1, 2, 'Bread', 4, 100, 2), (3, 2, 1, 'Eggs', 30, 100, 1), (4, 3, 1, 'Milk', 1, 200, 1), (5, 4, 1, 'Hay', 1, 50, 1), (6, 5, 1, 'Straw', 1, 100, 1), (7, 6, 1, 'Seed', 1, 100, 1);
        insert into credit values (1, 1, 1, 'CN001', 'Bad sack', '2024-04-01', 'CZK', -20, -24.2);
        insert into money values (1, 1, 100, '2024-03-10', 'bankTransfer'), (2, 1, 254, '2024-03-18', 'cash'), (10, 2, -21, '2024-07-01', 'cash'), (11, 1, -1000, '2024-07-02', 'cash');
        """;

    // The lines and the VAT of a document come from one query, as JSON.
    private const string Lines = "(select json_agg(json_build_object('position', l.pos, 'narration', l.label, 'quantity', l.quantity, 'lineTotal', l.net, 'taxRate', 'old:vat_rate:' || l.rate_id) order by l.pos)::text from bill_line l where l.bill_id = b.id)";
    private const string Vat = "(select json_agg(json_build_object('ratePercent', x.percent, 'base', x.net, 'vat', round(x.net * x.percent / 100, 2)))::text from (select r.percent, sum(l.net) as net from bill_line l join vat_rate r on r.id = l.rate_id where l.bill_id = b.id group by r.percent) x)";

    private static readonly string Mapping = $$"""
        { "mappingVersion": "1", "source": "old", "timeZone": "Europe/Prague",
          "entities": [
            { "target": "Parties.Company", "from": "firm", "key": ["id"],
              "fields": { "name": { "column": "name" }, "registrationNumber": { "column": "reg_no" }, "taxNumber": { "column": "vat_no" }, "country": { "value": "CZ" }, "addressLine1": { "column": "street" }, "addressCity": { "column": "city" }, "addressCountry": { "value": "CZ" } } },
            { "target": "Parties.Person", "from": "worker", "key": ["id"], "fields": { "firstName": { "column": "first_name" }, "lastName": { "column": "last_name" }, "email": { "column": "mail" } } },
            { "target": "Parties.Membership", "from": "worker", "alias": "job", "key": ["id"],
              "fields": { "companyId": { "ref": "Parties.Company", "column": "firm_id" }, "personId": { "ref": "Parties.Person", "column": "id" }, "relationshipCode": { "value": "employee" }, "validFrom": { "column": "since" } } },
            { "target": "Invoicing.Seller", "from": "shop", "key": ["id"],
              "fields": { "companyId": { "ref": "Parties.Company", "column": "firm_id" }, "defaultCurrency": { "value": "CZK" }, "invoiceNumberFormat": { "value": "{yyyy}{counter:0000}" }, "creditNoteNumberFormat": { "value": "CN{counter:000}" }, "accountNumber": { "column": "account" } } },
            { "target": "Invoicing.TaxRate", "from": "vat_rate", "key": ["id"], "fields": { "name": { "column": "label" }, "ratePercent": { "column": "percent" } } },
            { "target": "Invoicing.Invoice", "from": "bill", "key": ["id"], "query": "select b.*, {{Lines}} as lines, {{Vat}} as vat from bill b",
              "fields": { "sellerId": { "ref": "Invoicing.Seller", "column": "shop_id" }, "customerCompanyId": { "ref": "Parties.Company", "column": "firm_id" }, "documentNumber": { "column": "no" }, "issueDate": { "column": "issued" }, "dueDate": { "column": "due" },
                "currency": { "column": "currency" }, "totalLines": { "column": "net" }, "grandTotal": { "column": "total" }, "lines": { "column": "lines" }, "vatRows": { "column": "vat" }, "paymentMethod": { "column": "method" }, "paymentsKnown": { "column": "known" },
                "customerName": { "column": "printed_name" }, "customerAddressLine1": { "column": "printed_address" }, "customerTaxNumber": { "column": "printed_vat_no" }, "sellerName": { "column": "printed_shop_name" } } },
            { "target": "Invoicing.Invoice", "from": "credit", "key": ["id"],
              "query": "select c.*, json_build_array(json_build_object('narration', c.reason, 'lineTotal', c.net, 'taxRate', 'old:vat_rate:1'))::text as lines, json_build_array(json_build_object('ratePercent', 21, 'base', c.net, 'vat', c.total - c.net))::text as vat from credit c",
              "fields": { "documentType": { "value": "creditNote" }, "correctsInvoiceId": { "ref": "Invoicing.Invoice", "column": "bill_id", "table": "bill" }, "documentNumber": { "column": "no" }, "reason": { "column": "reason" }, "issueDate": { "column": "issued" },
                "totalLines": { "column": "net" }, "grandTotal": { "column": "total" }, "lines": { "column": "lines" }, "vatRows": { "column": "vat" } } },
            { "target": "Payments.Payment", "from": "money", "key": ["id"], "query": "select * from money where amount > 0",
              "fields": { "invoiceId": { "ref": "Invoicing.Invoice", "column": "bill_id", "table": "bill" }, "amount": { "column": "amount" }, "paidOn": { "column": "received" }, "method": { "column": "how" }, "receiptNumber": { "column": "receipt" } } },
            { "target": "Payments.Payment", "from": "paid_only", "key": ["id"], "query": "select b.id, b.paid_on from bill b where b.paid and not exists (select 1 from money m where m.bill_id = b.id and m.amount > 0)",
              "fields": { "invoiceId": { "ref": "Invoicing.Invoice", "column": "id", "table": "bill" }, "paidOnly": { "value": true }, "paidOn": { "column": "paid_on" } } },
            { "target": "Payments.Payment", "from": "refunds", "key": ["id"], "query": "select * from money where amount < 0",
              "fields": { "invoiceId": { "ref": "Invoicing.Invoice", "column": "bill_id", "table": "bill" }, "amount": { "column": "amount" }, "paidOn": { "column": "received" }, "method": { "column": "how" } } }
          ] }
        """;

    private readonly PostgreSqlTestServer _old = new();
    private string _source = string.Empty;

    /// <summary>The connection string of a new, empty target database.</summary>
    protected abstract string NewDatabase();

    protected abstract void UseProvider(DbContextOptionsBuilder builder, string connectionString);

    public async Task InitializeAsync()
    {
        await _old.StartAsync();
        _source = _old.EmptyDatabase(Guid.NewGuid().ToString("N"));
        await ExecuteAsync(OldSchema);
    }

    public async Task DisposeAsync() => await _old.DisposeAsync();

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await _old.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_source);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class Context(DbContextOptions<Context> options, ITenantContext tenant, IModuleCatalog catalog, IEnumerable<IModuleModel> models)
        : EolentDbContext(options, tenant, catalog, models);

    // What a load program registers: the modules of the application, the load and the writers; no web, no caller, no permissions.
    private async Task<ServiceProvider> HostAsync()
    {
        var connection = NewDatabase();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Parties:TombstoneSecret"] = "test-secret-of-the-installation" }).Build());
        services.AddSingleton<ICallerAccessor, AmbientCaller>();
        services.AddEolent(static modules => modules.AddModule(new PartiesModule()).AddModule(new InvoicingModule { AcceptsPaymentState = true }).AddModule(new PaymentsModule()));
        services.AddEolentTenancy();
        services.AddEolentData<Context>((_, options) => UseProvider(options, connection));
        services.AddEolentOutbox();
        services.AddEolentLoad();
        services.AddPartiesLoadWriters();
        services.AddInvoicingLoadWriters();
        services.AddPaymentsLoadWriters();
        services.AddInvoiceSumCheck(new InvoicingSourceTable("bill", "id", "shop_id", "old:shop:", "issued", "currency", "total"));
        services.AddCreditNoteSumCheck(new InvoicingSourceTable("credit", "id", "shop_id", "old:shop:", "issued", "currency", "total"));
        var host = services.BuildServiceProvider(validateScopes: true);
        using var tenant = AmbientTenantContext.Use(Tenant);
        await using var scope = host.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Context>().Database.EnsureCreatedAsync();
        return host;
    }

    private LoadRequest Request() => new() { Mapping = LoadMapping.Parse(Mapping), Source = new PostgreSqlLoadSource(_source), TenantId = Tenant, Key = Key };

    private static async Task<T> InScopeAsync<T>(ServiceProvider host, Func<IServiceProvider, Task<T>> work)
    {
        using var tenant = AmbientTenantContext.Use(Tenant);
        await using var scope = host.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    private static Task<List<T>> AllAsync<T>(ServiceProvider host)
        where T : class
        => InScopeAsync(host, static services => services.GetRequiredService<Context>().Set<T>().AsNoTracking().ToListAsync());

    private static Task<List<Invoice>> DocumentsAsync(ServiceProvider host)
        => InScopeAsync(host, static services => services.GetRequiredService<Context>().Set<Invoice>().AsNoTracking().Include(static i => i.Lines).Include(static i => i.VatRows).Include(static i => i.Instalments).ToListAsync());

    private static List<string> Sorted(IEnumerable<string> lines) => [.. lines.Order(StringComparer.Ordinal)];

    private static string Text(FormattableString text) => FormattableString.Invariant(text);

    [Fact]
    [Trait("requirement", "G1")]
    [Trait("requirement", "G2")]
    [Trait("requirement", "G3")]
    [Trait("requirement", "G4")]
    [Trait("requirement", "G5")]
    public async Task An_old_database_becomes_parties_finished_documents_and_payments_and_a_second_run_changes_nothing()
    {
        await using var host = await HostAsync();

        var result = await LoadRunner.RunAsync(host, Request());

        // More was given back than any payment of the invoice holds.
        Assert.Equal("Payments.Payment old:refunds:11 amount Payments.Legacy.RefundWithoutPayment", Assert.Single(result.Rejected.Select(static r => $"{r.Entity} {r.LegacyId} {r.Field} {r.Code}")));
        Assert.Equal(
            Sorted([
                "old:bill:2 Invoicing.Legacy.SnapshotOfToday customerName", "old:bill:2 Invoicing.Legacy.SnapshotOfToday sellerName",
                "old:bill:3 Invoicing.Legacy.SnapshotOfToday customerName", "old:bill:3 Invoicing.Legacy.SnapshotOfToday sellerName",
                "old:bill:4 Invoicing.Legacy.SnapshotOfToday customerName", "old:bill:4 Invoicing.Legacy.SnapshotOfToday sellerName",
                "old:bill:5 Invoicing.Legacy.SnapshotOfToday customerName", "old:bill:5 Invoicing.Legacy.SnapshotOfToday sellerName",
                "old:bill:6 Invoicing.Legacy.PaymentUnknown paymentState", "old:bill:6 Invoicing.Legacy.SnapshotOfToday customerName", "old:bill:6 Invoicing.Legacy.SnapshotOfToday sellerName",
                "old:refunds:10 Payments.Legacy.RefundOfPayment amount",
                "old:paid_only:2 Payments.Legacy.PaidWithoutPayment amount", "old:paid_only:3 Payments.Legacy.PaidDateUnknown paidAt", "old:paid_only:3 Payments.Legacy.PaidWithoutPayment amount",
            ]),
            Sorted(result.Marked.Select(static m => $"{m.LegacyId} {m.Code} {m.Field}")));
        Assert.Equal(3, (await AllAsync<Company>(host)).Count);
        Assert.Single(await AllAsync<Membership>(host));

        var documents = (await DocumentsAsync(host)).ToDictionary(static d => d.LegacyId!);
        Assert.Equal(7, documents.Count);
        Assert.Equal(
            Sorted(["20240001 354.00 paid 354.00", "20240002 121.00 partlyPaid 100.00", "20250001 242.00 paid 242.00", "20250002 60.50 unpaid 0.00", "20250003 121.00 unpaid 0.00", "20250004 121.00  "]),
            Sorted(documents.Values.Where(static d => !d.IsCreditNote).Select(static d => Text($"{d.DocumentNumber} {d.GrandTotal:0.00} {d.PaymentState} {d.PaidAmount:0.00}"))));

        var payments = await AllAsync<Payment>(host);
        Assert.Equal(
            Sorted(["20240001 100.00 2024-03-10 bankTransfer", "20240001 254.00 2024-03-18 cash", "20240002 -21.00 2024-07-01 cash", "20240002 121.00 2024-06-10 cash", "20250001 242.00 2025-01-24 bankTransfer"]),
            Sorted(payments.Select(static p => Text($"{p.InvoiceNumber} {p.Amount:0.00} {p.PaidAt:yyyy-MM-dd} {p.Method}"))));
        // Never a paid state without the payments that make it.
        foreach (var document in documents.Values.Where(static d => d.PaymentState == PaymentStates.Paid))
        {
            Assert.Equal(document.PaidAmount, payments.Where(p => p.InvoiceId == document.Id).Sum(static p => p.Amount));
        }

        // What is owed shows as it does for invoices confirmed in the application; what nobody said anything about is not taken for unpaid.
        var day = new DateOnly(2026, 1, 1);
        Assert.Equal(["20240002", "20250002", "20250003"], Sorted(documents.Values.Where(d => d.IsUnpaid && d.IsOverdue(day)).Select(static d => d.DocumentNumber!)));
        var customer = documents["old:bill:5"].CustomerCompanyId;
        var credit = await InScopeAsync(host, services => services.GetRequiredService<IInvoiceStore>().GetCreditFiguresAsync(customer, "CZK", CancellationToken.None));
        Assert.Equal((202.5m, 121m), (credit.Open, credit.Unknown));

        // The finished documents, as the module prints them.
        var first = InvoicePrint.Render(documents["old:bill:1"]);
        foreach (var expected in new[] { "20240001", "River Bakery as printed", "Old 7, Olomouc", "CZ-OLD-2", "Corner Shop as printed", "Flour", "Bread" })
        {
            Assert.Contains(expected, first, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("River Bakery today", first, StringComparison.Ordinal);
        Assert.Contains("Hill Farm", InvoicePrint.Render(documents["old:bill:2"]), StringComparison.Ordinal);
        // The number of the corrected invoice is read with a credit note, as the module's services do it.
        var note = documents["old:credit:1"];
        note.CorrectedDocumentNumber = documents["old:bill:1"].DocumentNumber;
        Assert.Contains("CN001", InvoicePrint.Render(note), StringComparison.Ordinal);

        var check = await LoadRunner.CheckAsync(host, new LoadCheckRequest { Mapping = LoadMapping.Parse(Mapping), Source = new PostgreSqlLoadSource(_source), TenantId = Tenant });
        Assert.Equal("failed", check.Verdict);
        Assert.All(check.Sums, static s => Assert.Equal("0", s.Difference));
        // The refund that could not be loaded stands until the owner accepts it.
        Assert.Equal("old:refunds:11", Assert.Single(check.Rejected).LegacyId);

        var second = await LoadRunner.RunAsync(host, Request());

        Assert.Single(second.Rejected);
        Assert.All(second.Entries, static e => Assert.Equal((0, 0), (e.Created, e.Updated)));
        Assert.Equal(7, (await DocumentsAsync(host)).Count);
        Assert.Equal(payments.Count, (await AllAsync<Payment>(host)).Count);
        Assert.Equal((await AllAsync<PaymentBalance>(host)).Sum(static b => b.PaidAmount), payments.Sum(static p => p.Amount));
        Assert.Equal(PaymentStates.Unpaid, (await DocumentsAsync(host)).Single(static d => d.LegacyId == "old:bill:5").PaymentState);

        // A payment that the old system received afterwards is added by the next run.
        await ExecuteAsync("insert into money values (3, 4, 60.5, '2025-02-10', 'bankTransfer'); update bill set paid = true where id = 4;");
        var third = await LoadRunner.RunAsync(host, Request());
        Assert.Single(third.Rejected);
        Assert.Equal((PaymentStates.Paid, 60.5m), (await DocumentsAsync(host)).Where(static d => d.LegacyId == "old:bill:4").Select(static d => (d.PaymentState!, d.PaidAmount!.Value)).Single());
    }

    [Fact]
    [Trait("requirement", "G4")]
    public async Task Invoices_loaded_before_their_payments_end_as_those_loaded_with_them()
    {
        await using var together = await HostAsync();
        await LoadRunner.RunAsync(together, Request());

        await using var later = await HostAsync();
        var invoicesOnly = LoadMapping.Parse(Mapping[..Mapping.IndexOf("    { \"target\": \"Payments.Payment\"", StringComparison.Ordinal)].TrimEnd().TrimEnd(',') + " ] }");
        var first = await LoadRunner.RunAsync(later, new LoadRequest { Mapping = invoicesOnly, Source = new PostgreSqlLoadSource(_source), TenantId = Tenant, Key = Key });

        // Until the payments are loaded nothing is known, so nothing is taken for unpaid.
        Assert.Equal(6, first.Marked.Count(static m => m.Code == "Invoicing.Legacy.PaymentUnknown"));
        Assert.All(await DocumentsAsync(later), static d => Assert.Null(d.PaymentState));
        Assert.Empty(await AllAsync<PaymentBalance>(later));

        await LoadRunner.RunAsync(later, Request());

        Assert.Equal(await OwedAsync(together), await OwedAsync(later));
    }

    [Fact]
    public async Task A_payment_that_appears_for_an_invoice_known_only_as_paid_takes_the_place_of_the_one_made_for_it()
    {
        await using var host = await HostAsync();
        await LoadRunner.RunAsync(host, Request());
        // Invoice 3 was only known as paid; now the old system has its payment.
        await ExecuteAsync("insert into money values (4, 3, 242, '2025-01-20', 'bankTransfer');");

        var second = await LoadRunner.RunAsync(host, Request());

        Assert.Contains("old:money:4 Payments.Legacy.PaidOnlyReplaced", second.Marked.Select(static m => $"{m.LegacyId} {m.Code}"));
        var invoice = (await DocumentsAsync(host)).Single(static d => d.LegacyId == "old:bill:3");
        Assert.Equal((PaymentStates.Paid, 242m), (invoice.PaymentState!, invoice.PaidAmount!.Value));
        Assert.Equal(242m, (await AllAsync<Payment>(host)).Where(p => p.InvoiceId == invoice.Id).Sum(static p => p.Amount));
    }

    [Fact]
    [Trait("requirement", "G2")]
    public async Task An_invoice_known_only_as_paid_that_was_credited_in_full_is_listed_as_nothing_to_pay()
    {
        await using var host = await HostAsync();
        await ExecuteAsync("""
            insert into bill (id, shop_id, firm_id, no, issued, due, currency, net, total, paid) values (7, 1, 3, '20250005', '2025-04-01', '2025-04-15', 'CZK', 100, 121, true);
            insert into bill_line values (8, 7, 1, 'Seed', 1, 100, 1);
            insert into credit values (2, 1, 7, 'CN002', 'Returned', '2025-04-02', 'CZK', -100, -121);
            insert into bill (id, shop_id, firm_id, no, issued, due, currency, net, total, paid) values (8, 1, 3, '20250006', '2025-04-01', '2025-04-15', 'CZK', 100, 121, true);
            insert into bill_line values (9, 8, 1, 'Seed', 1, 100, 1);
            insert into credit values (3, 1, 8, 'CN003', 'Returned', '2025-04-02', 'CZK', -10, -12.1);
            """);

        var result = await LoadRunner.RunAsync(host, Request());

        Assert.Contains("old:paid_only:7 Payments.Legacy.NothingOpen", result.Listed.Select(static l => $"{l.LegacyId} {l.Code}"));
        Assert.DoesNotContain(result.Rejected, static r => r.LegacyId == "old:paid_only:7");
        var invoice = (await DocumentsAsync(host)).Single(static d => d.LegacyId == "old:bill:7");
        Assert.DoesNotContain(await AllAsync<Payment>(host), p => p.InvoiceId == invoice.Id);
        // Nothing is owed after a credit note, in full or in part with the rest paid (PRD B4).
        Assert.Equal((PaymentStates.Paid, 0m), (invoice.PaymentState!, invoice.PaidAmount!.Value));
        var partly = (await DocumentsAsync(host)).Single(static d => d.LegacyId == "old:bill:8");
        Assert.Equal((PaymentStates.Paid, 108.9m), (partly.PaymentState!, partly.PaidAmount!.Value));
    }

    [Fact]
    public async Task A_receipt_number_longer_than_its_column_rejects_that_payment_alone()
    {
        await using var host = await HostAsync();
        await ExecuteAsync("update money set receipt = repeat('7', 51) where id = 2;");

        var result = await LoadRunner.RunAsync(host, Request());

        Assert.Contains("old:money:2 receiptNumber Eolent.Validation.TooLong", result.Rejected.Select(static r => $"{r.LegacyId} {r.Field} {r.Code}"));
        Assert.Contains(await AllAsync<Payment>(host), static p => p.Amount == 100m);
    }

    // Of every invoice: what it says about its payment, and what the balance of Payments holds as open.
    private static async Task<List<string>> OwedAsync(ServiceProvider host)
    {
        var balances = (await AllAsync<PaymentBalance>(host)).ToDictionary(static b => b.InvoiceId);
        return Sorted((await DocumentsAsync(host)).Where(static d => !d.IsCreditNote)
            .Select(d => Text($"{d.DocumentNumber} {d.PaymentState} {d.PaidAmount:0.00} {(balances.TryGetValue(d.Id, out var b) ? b.GrandTotal - b.PaidAmount : null):0.00}")));
    }

    [Fact]
    [Trait("requirement", "G4")]
    public async Task Where_the_old_system_says_nothing_about_payments_no_invoice_is_taken_for_unpaid()
    {
        await using var host = await HostAsync();
        var mapping = LoadMapping.Parse(Mapping[..Mapping.IndexOf("    { \"target\": \"Payments.Payment\"", StringComparison.Ordinal)].TrimEnd().TrimEnd(',') + " ] }");

        var result = await LoadRunner.RunAsync(host, new LoadRequest { Mapping = mapping, Source = new PostgreSqlLoadSource(_source), TenantId = Tenant, Key = Key });

        Assert.Equal(6, result.Marked.Count(static m => m.Code == "Invoicing.Legacy.PaymentUnknown"));
        Assert.All(await DocumentsAsync(host), static d => Assert.Null(d.PaymentState));
        Assert.Empty(await AllAsync<PaymentBalance>(host));
    }
}

[Trait("Category", "Database")]
[Trait("Database", "postgresql")]
[Collection("postgresql")]
public sealed class PostgreSqlLoadTests(PostgreSqlFixture server) : LoadContract
{
    protected override string NewDatabase() => server.EmptyConnectionString();

    protected override void UseProvider(DbContextOptionsBuilder builder, string connectionString) => builder.UseEolentPostgreSql(connectionString);
}

[Trait("Category", "Database")]
[Trait("Database", "sqlserver")]
[Collection("sqlserver")]
public sealed class SqlServerLoadTests(SqlServerFixture server) : LoadContract
{
    protected override string NewDatabase() => server.EmptyConnectionString();

    protected override void UseProvider(DbContextOptionsBuilder builder, string connectionString) => builder.UseEolentSqlServer(connectionString);
}
