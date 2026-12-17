# Shop API proposal

Set PRINTFLOW_BASE_URL to the server origin and PRINTFLOW_SHOP_ID to the
shop identifier. Use HTTPS outside development. The typed client is a stub.
The sibling student UI supplies the field names and enum vocabulary. The
shop endpoints, embedded PDF transport, authentication and server-side
idempotency still need backend agreement.

## GET /api/shops/{shopId}/orders

Return a JSON array of orders for review. Join the student multipart uploads
with their request metadata. Each file needs a stable key. Replace the short
illustrative PDF value below with base64 for the full original file.

```json
[{
  "orderId": "o-42", "tokenId": "A-104",
  "items": [{
    "fileKey": "f1", "fileName": "notes.pdf", "pdf": "JVBERi0xLjcK",
    "quotedPrice": 12,
    "request": {
      "colorMode": "BW", "sides": "DUPLEX", "copies": 2,
      "paperSize": "A4", "pageRange": "ALL", "pagesPerSheet": 2,
      "orientation": "AUTO"
    }
  }]
}]
```

Use BW or COLOR, SIMPLEX or DUPLEX, AUTO/PORTRAIT/LANDSCAPE, 1/2/4-up
and one-based page ranges. A4 maps to ISOA4. IndianLegal and NorthAmericaLegal
are distinct. If quotedPrice is absent, the console prices the original
request independently of the selected printer.

## GET /api/shops/{shopId}/policy

```json
{
  "firstPageSec": 60, "perPageSec": 30,
  "rates": [
    {"colorMode":"BW","sides":"DUPLEX","paperSizeId":"A4","pricePerSheet":2},
    {"colorMode":"COLOR","sides":"DUPLEX","paperSizeId":"A4","pricePerSheet":8}
  ]
}
```

Rates are decimal INR per physical sheet. Optional paperType is the expanded
native token. Supply all offered combinations. Missing rates block submission.

## POST /api/orders/{orderId}/status

Send `{"status":"READY"}` and expect a 2xx response. The client exposes this
operation for explicit integration. Mark Done is local per file. The console
does not publish order-wide status from individual spooler events.
The student's POST /orders and GET /orders/{orderId} remain separate.
Load orders adds unseen order IDs. HTTP failures surface without automatic replay.
