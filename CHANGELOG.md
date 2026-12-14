# Changelog

Every released version of the `Eolent.Payments*` packages, newest first. While the version is `0.x` a breaking change is allowed but must be recorded here (hub ADR 0004).

## Unreleased

### Changed

- **Built on the kernel, Invoicing and Parties `0.2.0-alpha.8`** (`<Version>`, `module.json`, the `invoicing` range and the three version properties). The payment of a seller without an invoice reads the seller through `ISellerLookup`, which first ships in Invoicing `0.2.0-alpha.8`.

### Added

- **Recording a payment** (PRD R1 to R4, P1, H1, H2, A1): `POST /api/v1/payments` (permission `Payments.Payments.Record`, `Idempotency-Key` required), `GET /api/v1/payments` with filters and paging and `GET /api/v1/payments/{paymentId}` (permission `Payments.Payments.Read`). A payment is for one confirmed invoice of the same seller in the same currency, or for none; `paidAt` is taken with any offset, returned in UTC and never more than five minutes ahead; the accounting amount is computed from the invoice's rate or stated by the caller; the channel is the default of the method or required. The `Payment` entity is immutable.
- **Refunds and reversals** (PRD P2, P3, R4): `POST /api/v1/payments/{paymentId}/refunds` (permission `Payments.Payments.Refund`) gives back at most the payment's amount minus its refunds that are not reversed, with its own method, channel and `paidAt` and the payment's currency, invoice and seller (the caller sends a positive amount, the record is negative); a reversed payment cannot be refunded. `POST /api/v1/payments/{paymentId}/actions/reverse` (permission `Payments.Payments.Reverse`) cancels a payment or a refund with a record of the full amount with the sign flipped, which takes the original's method, channel, location and register; a reversal is never reversed, a record is reversed at most once, and a payment with refunds that are not reversed cannot be reversed. Both need an `Idempotency-Key`. `GET /api/v1/payments/{paymentId}` also shows the refunds and the reversal that point at the record (`refunds`, `reversal`).
- **The balance of an invoice** (PRD P4 to P6, B3 and the version of B1): `GET /api/v1/payment-balances` (`filter[invoiceId]`, `filter[state]`) and `GET /api/v1/payment-balances/{invoiceId}` (permission `Payments.Payments.Read`) show the grand total, the sum of the signed amounts, the outstanding amount, the state (`unpaid`, `partlyPaid`, `paid`, `overpaid`) and a `version` that starts at 1 with the first record of the invoice and grows with every record. An invoice with no record has no balance: it is not listed and reading it answers `404`.
- **The Contracts** (PRD K1): `IPaymentLookup` (a record by id, the records of an invoice) and `IPaymentBalanceLookup` (the balance of one invoice or of many), with `PaymentInfo`, `PaymentBalanceInfo` and `PaymentBalanceStates`. The module registers them.
- **Concurrency** (PRD X1): the database holds `Payment.Sequence` (the place of a refund or a reversal among the records of its original) unique per original, and a record reversed at most once; the version of a balance is its concurrency token. Two refunds that together exceed the payment, or two reversals of one record, never both succeed, on PostgreSQL and SQL Server. The loser of a race answers `412`; repeat with the same `Idempotency-Key`.
- **Tables:** the new table `payments_balance` and the new column `Payment.Sequence` (with two unique indexes and a check on it) need a migration in the application. Nothing is published or sent to Invoicing yet (P7, P8, B1 events, B2, K2 follow).
- **The channel defaults** as ten tenant settings, `Payments.DefaultChannel.<Method>`, declared in `module.json` (`Cash` is `inPerson`, `BankTransfer` is `remote`, the others `none`); any value that is not a channel is read as `none`.
- **Table `payments_payment`:** the module ships no migrations, so the application adds one in its own project for it. Amounts have two decimals; the database checks that the sign follows the kind, that only a refund or a reversal has an original, and that the channel is known.
- `openapi/payments.v1.json`, the golden OpenAPI description of a host with Payments, Invoicing and Parties.
- The repository: the layout, the build, the checks and the release workflow, with an empty module (the event names, the kinds and channels, the settings prefix).
