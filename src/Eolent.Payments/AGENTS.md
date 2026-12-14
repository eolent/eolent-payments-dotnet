# AGENTS.md: the Payments module

The specification is the hub's `docs/prd/payments.md`; it comes first. Layout: `Contracts` (the events), `Domain`, `Application` (use cases, the handler of `invoicing.invoice.confirmed`, settings), `Infrastructure` (tables), `Api` (manifest, registration, operations), and the package `Eolent.Payments`.

## Built so far

Recording a payment (PRD R1 to R4, P1, H1, H2, A1; X2 by the platform's checks): the immutable `Payment` entity, `PaymentService.RecordAsync`, `GET`/`POST /api/v1/payments`, the channel defaults as declared settings.
Refunds and reversals (P2, P3; the detail read of A1 shows the refunds and the reversal of a record), the balance of an invoice (P4 to P6, B3 and the version of B1: `PaymentBalance`, `GET /api/v1/payment-balances` and `/{invoiceId}`),
the module's Contracts (K1: `IPaymentLookup`, `IPaymentBalanceLookup`) and the concurrency rules (X1). Not built yet: the handler of `invoicing.invoice.confirmed` (P7), the events (P8, the publishing of B1, K2) and the write of the state to Invoicing (B2); the CI list `--allow-missing` names them.

## Things worth knowing

- Invoicing is read through `IInvoiceLookup` and `ISellerLookup` of `Eolent.Invoicing.Contracts` only (hub ADR 0009); a payment holds the invoice, the seller and the invoice number as plain values with no foreign key.
- The platform's `.Idempotent()` accepts an `Idempotency-Key` but does not require one; the record endpoint requires it itself (R4), so the generated OpenAPI parameter still reads `required: false`.
- A body path in a validation item is a JSON Pointer (`/channel`).
- Money is `decimal` with two places (`MoneyRules`); `paidAt` and `recordedAt` are kept in UTC and truncated to a microsecond, which is what the databases hold.
- The Payment table has the alternate key `(TenantId, Id)` so that a refund or a reversal can point at a record of its own tenant only; the database already checks the sign against the kind (`ck_payments_payment_sign`) for the later slices.
- **Concurrency (X1) is enforced in the database, not by reading first.** A refund or a reversal is saved with `Payment.Sequence`, its place among the records that point at the same original (count + 1); the unique index `ux_payments_payment_sequence` lets one of two requests that read the same records win, and `ux_payments_payment_reversal` makes a record reversed at most once. `PaymentService.CommitAsync` turns the `UniqueViolationException` of the loser into a `ConcurrencyConflictException`. The balance's `Version` (`long`, 1 when it opens) is the concurrency token of its row, so two records of one invoice cannot both apply to the same version; the first record of an invoice opens the balance, and two first records race on the key. Payment rows are never updated (that would put a change of an immutable record into the audit log).
- **The loser answers `412`, and the client repeats with the same `Idempotency-Key`.** The endpoints do not wrap the use case in the kernel's `ConflictRetry`: it runs the work in a new scope, and the claim of an `Idempotency-Key` is saved by the unit of work of the request's scope, so a retry in another scope would lose the replay of a repeated request. A caller that is not an HTTP request can wrap `RefundAsync`, `ReverseAsync` and `RecordAsync` in `ConflictRetry` (the tests do).
- **The seam for the events and for Invoicing is `PaymentService.AfterBalanceChangedAsync`.** It runs inside the unit of work, after the balance has been moved and before the commit, with the balance, its previous state (null when the record opened it) and the record. P8, the events of B1 and the call of B2 belong there; nothing is published yet.
- A balance exists only from the first record of an invoice (P6): `GET /payment-balances/{invoiceId}` answers 404 for an invoice with none and the list leaves it out. `outstanding` is zero when the invoice is paid or overpaid. A balance's `version` is a number, not an entity tag. A payment without an invoice has no balance.
- The accounting amount of a refund is the amount times the invoice's rate; without an invoice in a foreign currency it is the same part of the payment's accounting amount.
- `Payment.Sequence` and the table `payments_balance` are new in this slice: the application adds a migration for them.
