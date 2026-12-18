# Local student API

The desktop hosts three routes on `http://localhost:5050`. JSON uses camelCase.
Only configured browser origins may make cross-origin requests. Local programs
can connect without an Origin header. Treat order IDs as private lookup keys.

- `GET /api/shops/{shopId}/capabilities` returns shopId, shopName, colorModes,
  sides, paperSizes, pagesPerSheet and rates. Active Windows queues supply
  supported combinations. Prices are INR per sheet. Software handles 1/2/4-up.
- `POST /api/orders` takes multipart repeated `files` in item order and one
  JSON `order` part with shopId and items. Each item has fileKey, fileName
  and request (colorMode, sides, copies, paperSize, pageRange, pagesPerSheet,
  orientation). Up to 20 PDFs and 64 MiB total, including up to 128 KiB of
  ordinary metadata. The server checks extension, signature, PDF parsing, ranges and
  queue support. A 201 response includes orderId, tokenId, status and items
  with fileName and status. Uploads never initiate printing.
- `GET /api/orders/{orderId}` returns the same fields plus createdAt, updatedAt
  and numeric finalPrice in INR. Each file starts at its server quote and
  takes the operator-approved price on confirmation. Status moves from
  RECEIVED to PROCESSING on confirmation. Dispatch errors yield FAILED.
  Only operator verification marks a file READY.

Errors carry code and message. The listener has no operator or printer routes.

## Customer names and locked uploads

The optional order-level `customerName` accepts up to 80 characters on one
line. Tokens are formatted as `#001`, `#002` and so on. The counter resets
at local midnight. Always use the opaque orderId for lookup.

For a locked item, keep the ordinary filename ending in .pdf and the same
request. Use either a UTF-8 JSON envelope as the corresponding files part
or put the envelope in `items[i].encrypted` and omit that files part.
Remaining files parts follow item order. The overall 64 MiB limit includes
base64 overhead. The 128 KiB metadata limit applies to orders without inline
envelopes.

```json
{
  "ciphertext": "<base64 ciphertext followed by 16-byte authentication tag>",
  "salt": "<base64 16 to 64 random bytes>",
  "iv": "<base64 12 random bytes>",
  "iterations": 600000
}
```

Use PBKDF2-HMAC-SHA256 over the UTF-8 password with 100000 to 2000000
iterations and a 32-byte derived key. Encrypt PDF bytes with AES-256-GCM,
a fresh IV and no additional authenticated data. Never send a password.
The desktop authenticates and checks the PDF in memory at print time.
Until all locked items have a confirmed price, finalPrice is null. The
operator must approve before dispatch. Native password-protected PDF
documents require an unlocked export before upload.

# Remote shop API proposal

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
