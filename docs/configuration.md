


## Currency

By default estimates are priced in the pricing service's default currency (USD). To request another
currency, for example Danish kroner, use any of (highest priority first):

1. `--currency DKK`
2. the `CLOUDCOSTIFY_CURRENCY` environment variable
3. `CostEstimation:Currency` in configuration (or `CostEstimation__Currency` as an environment variable)

The value must be a three-letter ISO-4217 code. The CLI sends it to the estimation API as a `currency`
query parameter and **fails with an error if the response is in a different currency**, so amounts are
never shown in the wrong currency. `--budget` is interpreted in the estimate's currency, and a budget in
the config file must declare the same currency. Non-USD amounts are shown with their code
(`1,234.50 DKK`); USD output is unchanged. The pricing service must support the requested currency.
