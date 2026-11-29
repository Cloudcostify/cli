


## Machine-readable report and exit policy

Use `--out-json <path>` to write a versioned JSON report next to the Markdown report, and the opt-in
`--fail-on-budget` / `--fail-on-unsupported` flags to fail the pipeline. Without these flags the exit
code is unchanged (`0` on success, `1` on error).

```bash
cloudcostify --budget 500 --out-json cloudcostify-report.json --fail-on-budget --fail-on-unsupported
```

| Exit code | Meaning |
|---|---|
| `0` | Estimate succeeded and no enabled policy was violated |
| `1` | The CLI failed (unchanged) |
| `2` | `--fail-on-budget` and the monthly estimate is above `--budget` |
| `3` | `--fail-on-unsupported` and at least one resource could not be priced |

If both policies are violated, exit code `2` is returned.

The JSON report has `schemaVersion: 1` and contains: `provider`, `cloudProvider`, `currency`,
`estimateType` (`"point"`; the API returns a single estimate, not a floor/ceiling range), `cost`
(`perHour`, `perDay`, `perMonth`, `perYear`), `resources` (kind, name, sku, `perMonth`),
`unsupportedResources`, `complete` (`false` when any resource could not be priced), `budget` and
`delta` (both `null` when not applicable). Locations, resource-group names and server names are not
included. A report with `complete: false` is a lower bound and must not be treated as the full cost.
