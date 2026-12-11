# AGENTS.md: the Payments module

The specification is the hub's `docs/prd/payments.md`; it comes first. Layout: `Contracts` (the events), `Domain`, `Application` (use cases, the handler of `invoicing.invoice.confirmed`, settings), `Infrastructure` (tables), `Api` (manifest, registration, operations), and the package `Eolent.Payments`.

## Built so far

Recording a payment (PRD R1 to R4, P1, H1, H2, A1; X2 by the platform's checks): the immutable `Payment` entity, `PaymentService.RecordAsync`, `GET`/`POST /api/v1/payments`, the channel defaults as declared settings. Not built yet: refunds and reversals (P2, P3, X1), the balance (P4 to P6, B1, B3), the handler of `invoicing.invoice.confirmed` (P7), the events (P8, B1, K2), the write of the state to Invoicing (B2) and the module's Contracts (K1); the CI list `--allow-missing` names them.

## Things worth knowing

- Invoicing is read through `IInvoiceLookup` and `ISellerLookup` of `Eolent.Invoicing.Contracts` only (hub ADR 0009); a payment holds the invoice, the seller and the invoice number as plain values with no foreign key.
- The platform's `.Idempotent()` accepts an `Idempotency-Key` but does not require one; the record endpoint requires it itself (R4), so the generated OpenAPI parameter still reads `required: false`.
- A body path in a validation item is a JSON Pointer (`/channel`).
- Money is `decimal` with two places (`MoneyRules`); `paidAt` and `recordedAt` are kept in UTC and truncated to a microsecond, which is what the databases hold.
- The Payment table has the alternate key `(TenantId, Id)` so that a refund or a reversal can point at a record of its own tenant only; the database already checks the sign against the kind (`ck_payments_payment_sign`) for the later slices.

