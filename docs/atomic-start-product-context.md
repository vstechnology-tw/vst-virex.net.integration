# Atomic Start product context

`SystemStartRequest.ProductInfo` is optional. When omitted or null, Start uses the current product. When supplied, the receiver copies `AdditionalFields` and saves the accepted product snapshot with each result. A Start rejected before the product is committed leaves the current product unchanged. Virex can commit the product before the final Start checks. If those checks reject the request, the new product remains current. Use `productInfoChanged` or query ProductInfo to confirm the current product. See [Command completion and errors](communication-errors.md).

`ProductInfo.AdditionalFields` and `ResultSummary.AdditionalFields` are optional generic string maps. Keys are application-defined and nonempty. Missing fields and fields containing an empty string are different; null values are invalid. `ProductInfo.Snapshot()` owns a read-only dictionary copy. Existing six field names retain their meaning.

REST Start and scoped Start use the same nested `productInfo` shape. MQTT `StartWithOptionsAsync` forwards it, and TCP callers use `SendStartWithOptionsAsync`. Existing overloads and omitted fields retain their prior wire shape. Extra fields do not redefine recipe/condition semantics, perform defect aggregation, or authorize a change of operation source.
