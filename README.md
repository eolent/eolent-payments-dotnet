# Eolent.Payments

The **Payments** add-on module of [Eolent](https://github.com/eolent/eolent): it records the money received against invoices of the [Invoicing](https://github.com/eolent/eolent-invoicing-dotnet) add-on (and without an invoice), its refunds and its reversals, keeps the balance of each invoice, tells Invoicing the invoice's paid state, and publishes an event for every change. It does not import bank statements, match payments automatically or talk to payment gateways in v1.

Under construction and not released: the module is empty. The specification is in the hub: the PRD [`docs/prd/payments.md`](https://github.com/eolent/eolent/blob/main/docs/prd/payments.md). The screens will be in `eolent-payments-react`.

## Work on it

```bash
dotnet build                                          # warnings are errors
dotnet test --filter "Category!=Database"             # the module's tests and the architecture rules
```

See [`AGENTS.md`](AGENTS.md). Licence: Apache-2.0.
