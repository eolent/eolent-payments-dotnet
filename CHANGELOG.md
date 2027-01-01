# Changelog

Every released version of the `Eolent.Payments*` packages, newest first. While the version is `0.x` a breaking change is allowed but must be recorded here (hub ADR 0004).

## Unreleased

**A load leaves out an invoice known only as paid that asks for nothing** (PRD G2): one credited in full, or covered by its payments, is listed as `Payments.Legacy.NothingOpen` and no longer rejected. Needs a load kernel with `LoadRecord.LeaveOut`.

### Added

- **Loading the payments of an old system** (hub `spec/load.md`): the new package `Eolent.Payments.Load` registers, in a load program, how a payment is written (`services.AddPaymentsLoadWriters()`, after `AddEolentLoad()`). Each old payment row becomes a payment with its own date and amount; the balance of the invoice and its payment state in Invoicing are written with it (the program grants `AcceptsPaymentState`). Where the old system holds only that an invoice was paid, one payment of the open amount is written on the paid date, or on the due date when there is none, and marked. A paid state never comes without a payment. An invoice the old payments say nothing about is unpaid right after the load; a negative old payment becomes a refund. When a later run brings the payment of an invoice that was only known as paid, the payment made for it is reversed, so the money is not counted twice. No route, no event and no migration of this module. The balance a load opens takes the invoice's credited total (PRD B4), so an invoice that a credit note settled is not left unpaid.
**Credit notes change what is due** (PRD B4). When a credit note is confirmed, the balance of the invoice takes its credited total: a fully credited invoice owes nothing and is `paid`, a partly credited one owes the rest, and money already paid above that shows as `overpaid`. A balance has `creditedTotal` and `amountDue`; `payments.invoice.balance-changed` carries `creditedTotal`; `payments.invoice.paid` has no `paymentId`, `kind` and `paidAt` when a credit note settled the invoice. The application adds a migration for the new column `CreditedTotal` of `payments_balance` (default 0). Balances of invoices credited before the upgrade take the credited total with the next credit note only. Needs an Invoicing whose lookup gives the credited total.

## 0.2.0-alpha.19

**Upgrade note:** raise the kernel, `Eolent.Invoicing` and `Eolent.Parties` to `0.2.0-alpha.19`; **the module needs Invoicing and Parties `0.2.0-alpha.19` or later** in the `0.2` minor (the `invoicing` range of `module.json` is `>=0.2.0-alpha.19 <0.3.0`). Raise `Eolent.Payments` to `0.2.0-alpha.19` in `Directory.Packages.props`, then restore.

- Released with every kernel release at the kernel's version (hub ADR 0024); no change of its own.

## 0.2.0-alpha.18

**Upgrade note:** raise the kernel, `Eolent.Invoicing` and `Eolent.Parties` to `0.2.0-alpha.18`; **the module needs Invoicing and Parties `0.2.0-alpha.18` or later** in the `0.2` minor (the `invoicing` range of `module.json` is `>=0.2.0-alpha.18 <0.3.0`). The module has no change of tables.

### Added

- The titles and details of the errors the module adds to the kernel's message catalog in German, Spanish, French, Italian, Brazilian Portuguese, Polish, Dutch, Slovak, Japanese and Simplified Chinese next to English and Czech, as machine drafts that are unreviewed.

### Changed

- **Raised to the kernel's `0.2.0-alpha.18`**, together with Invoicing and Parties `0.2.0-alpha.18` (`<Version>`, `module.json`, the `invoicing` range and the version properties), one version for all of Eolent (hub ADR 0024).

## 0.2.0-alpha.17

**Upgrade note:** raise the kernel, `Eolent.Invoicing` and `Eolent.Parties` to `0.2.0-alpha.17`; **the module needs Invoicing and Parties `0.2.0-alpha.17` or later** in the `0.2` minor (the `invoicing` range of `module.json` is `>=0.2.0-alpha.17 <0.3.0`). The module itself is unchanged and has no change of tables.

### Changed

- **Raised to the kernel's `0.2.0-alpha.17`**, together with Invoicing and Parties `0.2.0-alpha.17` (`<Version>`, `module.json`, the `invoicing` range and the version properties), one version for all of Eolent (hub ADR 0024). The kernel's people lookup moved from `GET /api/v1/people` to `GET /api/v1/user-lookup` in that release; this module does not call it. The code of the module is unchanged.

## 0.2.0-alpha.15

**Upgrade note:** raise the kernel, `Eolent.Invoicing` and `Eolent.Parties` to `0.2.0-alpha.15`; **the module needs Invoicing and Parties `0.2.0-alpha.15` or later** in the `0.2` minor (the `invoicing` range of `module.json` is `>=0.2.0-alpha.15 <0.3.0`). The module itself is unchanged and has no change of tables.

### Changed

- **Built on the kernel, Invoicing and Parties `0.2.0-alpha.15`** (`<Version>`, `module.json`, the `invoicing` range and the version properties), one version for all of Eolent (hub ADR 0024). The code of the module is unchanged.

## 0.2.0-alpha.14

**Upgrade note:** raise the kernel, `Eolent.Invoicing` and `Eolent.Parties` to `0.2.0-alpha.14`; **the module needs Invoicing and Parties `0.2.0-alpha.14` or later** in the `0.2` minor (the `invoicing` range of `module.json` is `>=0.2.0-alpha.14 <0.3.0`). The module itself is unchanged and has no change of tables.

### Changed

- **Built on the kernel, Invoicing and Parties `0.2.0-alpha.14`** (`<Version>`, `module.json`, the `invoicing` range and the version properties), one version for all of Eolent (hub ADR 0024). The code of the module is unchanged.

## 0.2.0-alpha.13

**Upgrade note:** raise the kernel, `Eolent.Invoicing` and `Eolent.Parties` to `0.2.0-alpha.13`; **the module needs Invoicing and Parties `0.2.0-alpha.13` or later** in the `0.2` minor (the `invoicing` range of `module.json` is `>=0.2.0-alpha.13 <0.3.0`). Versions alpha.10 to alpha.12 of this module were never released. No change of tables.

### Changed

- **Built on the kernel, Invoicing and Parties `0.2.0-alpha.13`** (`<Version>`, `module.json`, the `invoicing` range and the version properties).

### Fixed

- **The description of `GET /api/v1/payments/{paymentId}` lists every field of the record as `required`** (it listed only `refunds` and `reversal`): the backend always wrote them, the rows of the list already had them required, and a generated client had to treat `id`, `amount` and the rest as possibly absent. **Only the description changes, the answers are the same;** a generated TypeScript client now types the fields as present. `PaymentDetailResponse` now takes the fields in its constructor (`PaymentDetailResponse.Of(record, refunds, reversal)` replaces `new PaymentDetailResponse(record, refunds, reversal)`; the type is part of the module's API surface only for its own endpoint).

## 0.2.0-alpha.9

First release of the module. **Upgrade note, for an application that adds it:** raise the kernel, `Eolent.Invoicing` and `Eolent.Parties` to `0.2.0-alpha.9` in `Directory.Packages.props`, add `Eolent.Payments`, register `new PaymentsModule()` next to `new InvoicingModule { AcceptsPaymentState = true }` (without that setting the paid state is not written to Invoicing, and the outbox delivers the write again until it is), and add the module's model to the application's context. **The module ships no migrations; add one in the application** for its tables and indexes, among them `payments_balance`, `Payment.Sequence` and the unique index `ux_payments_payment_confirmation`. Parties has a schema change of its own in this version (see its changelog). A confirmed invoice has a balance, unpaid, from its confirmation: a first record on it is version 2.

### Changed

- **Built on the kernel, Invoicing and Parties `0.2.0-alpha.9`** (`<Version>`, `module.json`, the `invoicing` range and the three version properties). The payment of a seller without an invoice reads the seller through `ISellerLookup`, which first ships in Invoicing `0.2.0-alpha.8`; **the module needs Invoicing and Parties `0.2.0-alpha.9` or later** in the `0.2` minor.

### Added

- **Events and Invoicing** (PRD P6, P7, P8, B1, B2, K2): every record publishes one event, `payments.payment.received`, `.refunded` or `.reversed`, and every change of a balance publishes `payments.invoice.balance-changed` (and `payments.invoice.paid` when it enters `paid` or `overpaid`), in the unit of work of the change; the data are in `PaymentEvents.cs` and hold no person and no note. The module consumes `invoicing.invoice.confirmed`: the balance of the invoice comes into being at version 1 (**from now on a confirmed invoice has a balance, unpaid, before any record**), and an invoice confirmed `paidAtConfirmation` with a grand total above zero gets one `inPerson` payment of the grand total, marked `recordedAtConfirmation`, held to one per invoice by the unique index `ux_payments_payment_confirmation` (a **new index, to be added by the application's migration**). After every balance change the module writes the paid state and the balance's version to Invoicing through `IInvoicePaymentState`, `overpaid` as `paid`, by an outbox subscriber that is delivered again when the host has not granted the write (`new InvoicingModule { AcceptsPaymentState = true }`); records never depend on it. `module.json` declares the five published events and the one consumed. Only H3 (the screens, in the frontend package) is not built.
- **Recording a payment** (PRD R1 to R4, P1, H1, H2, A1): `POST /api/v1/payments` (permission `Payments.Payments.Record`, `Idempotency-Key` required), `GET /api/v1/payments` with filters and paging and `GET /api/v1/payments/{paymentId}` (permission `Payments.Payments.Read`). A payment is for one confirmed invoice of the same seller in the same currency, or for none; `paidAt` is taken with any offset, returned in UTC and never more than five minutes ahead; the accounting amount is computed from the invoice's rate or stated by the caller; the channel is the default of the method or required. The `Payment` entity is immutable.
- **Refunds and reversals** (PRD P2, P3, R4): `POST /api/v1/payments/{paymentId}/refunds` (permission `Payments.Payments.Refund`) gives back at most the payment's amount minus its refunds that are not reversed, with its own method, channel and `paidAt` and the payment's currency, invoice and seller (the caller sends a positive amount, the record is negative); a reversed payment cannot be refunded. `POST /api/v1/payments/{paymentId}/actions/reverse` (permission `Payments.Payments.Reverse`) cancels a payment or a refund with a record of the full amount with the sign flipped, which takes the original's method, channel, location and register; a reversal is never reversed, a record is reversed at most once, and a payment with refunds that are not reversed cannot be reversed. Both need an `Idempotency-Key`. `GET /api/v1/payments/{paymentId}` also shows the refunds and the reversal that point at the record (`refunds`, `reversal`).
- **The balance of an invoice** (PRD P4 to P6, B3 and the version of B1): `GET /api/v1/payment-balances` (`filter[invoiceId]`, `filter[state]`) and `GET /api/v1/payment-balances/{invoiceId}` (permission `Payments.Payments.Read`) show the grand total, the sum of the signed amounts, the outstanding amount, the state (`unpaid`, `partlyPaid`, `paid`, `overpaid`) and a `version` that starts at 1 with the first record of the invoice and grows with every record. An invoice with no record has no balance: it is not listed and reading it answers `404`.
- **The Contracts** (PRD K1): `IPaymentLookup` (a record by id, the records of an invoice) and `IPaymentBalanceLookup` (the balance of one invoice or of many), with `PaymentInfo`, `PaymentBalanceInfo` and `PaymentBalanceStates`. The module registers them.
- **Concurrency** (PRD X1): the database holds `Payment.Sequence` (the place of a refund or a reversal among the records of its original) unique per original, and a record reversed at most once; the version of a balance is its concurrency token. Two refunds that together exceed the payment, or two reversals of one record, never both succeed, on PostgreSQL and SQL Server. The loser of a race answers `412`; repeat with the same `Idempotency-Key`.
- **Tables:** the new table `payments_balance` and the new column `Payment.Sequence` (with two unique indexes and a check on it) need a migration in the application.
- **The channel defaults** as ten tenant settings, `Payments.DefaultChannel.<Method>`, declared in `module.json` (`Cash` is `inPerson`, `BankTransfer` is `remote`, the others `none`); any value that is not a channel is read as `none`.
- **Table `payments_payment`:** the module ships no migrations, so the application adds one in its own project for it. Amounts have two decimals; the database checks that the sign follows the kind, that only a refund or a reversal has an original, and that the channel is known.
- `openapi/payments.v1.json`, the golden OpenAPI description of a host with Payments, Invoicing and Parties.
- The repository: the layout, the build, the checks and the release workflow, with an empty module (the event names, the kinds and channels, the settings prefix).
