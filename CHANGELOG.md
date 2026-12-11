# Changelog

Every released version of the `Eolent.Payments*` packages, newest first. While the version is `0.x` a breaking change is allowed but must be recorded here (hub ADR 0004).

## Unreleased

### Changed

- **Built on the kernel, Invoicing and Parties `0.2.0-alpha.8`** (`<Version>`, `module.json`, the `invoicing` range and the three version properties). The payment of a seller without an invoice reads the seller through `ISellerLookup`, which first ships in Invoicing `0.2.0-alpha.8`.

### Added

- **Recording a payment** (PRD R1 to R4, P1, H1, H2, A1): `POST /api/v1/payments` (permission `Payments.Payments.Record`, `Idempotency-Key` required), `GET /api/v1/payments` with filters and paging and `GET /api/v1/payments/{paymentId}` (permission `Payments.Payments.Read`). A payment is for one confirmed invoice of the same seller in the same currency, or for none; `paidAt` is taken with any offset, returned in UTC and never more than five minutes ahead; the accounting amount is computed from the invoice's rate or stated by the caller; the channel is the default of the method or required. The `Payment` entity is immutable.
- **The channel defaults** as ten tenant settings, `Payments.DefaultChannel.<Method>`, declared in `module.json` (`Cash` is `inPerson`, `BankTransfer` is `remote`, the others `none`); any value that is not a channel is read as `none`.
- **Table `payments_payment`:** the module ships no migrations, so the application adds one in its own project for it. Amounts have two decimals; the database checks that the sign follows the kind, that only a refund or a reversal has an original, and that the channel is known.
- `openapi/payments.v1.json`, the golden OpenAPI description of a host with Payments, Invoicing and Parties.
- The repository: the layout, the build, the checks and the release workflow, with an empty module (the event names, the kinds and channels, the settings prefix).
