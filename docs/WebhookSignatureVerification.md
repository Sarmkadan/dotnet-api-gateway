# Webhook Signature Verification

## Overview

All webhook deliveries are signed using HMAC-SHA256 to ensure authenticity and integrity. Each outgoing webhook request includes an `X-Signature` header that recipients can use to verify the payload originated from this gateway and has not been tampered with.

## Signature Format

The `X-Signature` header uses the following format:

```
X-Signature: t=<timestamp>,v1=<current_signature>[,v0=<previous_signature>]
```

- `t`: Unix timestamp in seconds (for replay protection)
- `v1`: HMAC-SHA256 signature using the current secret
- `v0` (optional): HMAC-SHA256 signature using the previous secret (included during secret rotation rollover)

During secret rotation, both signatures are included for a 24-hour grace period to allow receivers time to update their verification logic. After 24 hours, only the current secret signature (`v1`) is included.

## Signature Generation

The signature is computed as:

```
signature = HMAC-SHA256(secret, "<timestamp>.<json_payload>")
```

Where:
- `secret` is the current secret for the subscription (or previous secret for `v0`)
- `timestamp` is the current Unix timestamp in seconds
- `json_payload` is the JSON-serialized webhook event body

## Verification Process

To verify a webhook signature:

1. Extract the timestamp and all signatures from the `X-Signature` header
2. Verify the timestamp is recent (within the last 5 minutes to prevent replay attacks)
3. Compute the expected signature using your configured secret
4. Compare the computed signature with the received signature(s) using constant-time comparison
5. Accept the webhook if **any** of the provided signatures matches (supports rotation rollover)

### Example (Python)

```python
import hmac
import hashlib
import time

def verify_signature(payload_body, signature_header, current_secret, previous_secret=None):
    """
    Verify webhook signature supporting dual-signature format during rotation.
    
    Args:
        payload_body: Raw request body as string
        signature_header: Value of X-Signature header
        current_secret: Current webhook secret
        previous_secret: Previous webhook secret (optional, for rotation grace period)
    
    Returns:
        True if signature is valid, False otherwise
    """
    # Parse header: t=<timestamp>,v1=<sig1>[,v0=<sig0>]
    parts = signature_header.split(',')
    timestamp = parts[0].split('=')[1]
    
    # Extract all signatures (v1, v0, etc.)
    signatures = {}
    for part in parts[1:]:
        key, value = part.split('=', 1)
        signatures[key] = value
    
    # Verify timestamp is recent (within 5 minutes)
    current_time = int(time.time())
    if abs(current_time - int(timestamp)) > 300:
        return False
    
    # Compute expected signature
    message = f"{timestamp}.{payload_body}"
    
    # Check v1 (current secret)
    if 'v1' in signatures:
        expected = hmac.new(
            current_secret.encode('utf-8'),
            message.encode('utf-8'),
            hashlib.sha256
        ).hexdigest()
        if hmac.compare_digest(expected, signatures['v1']):
            return True
    
    # Check v0 (previous secret) if provided
    if previous_secret and 'v0' in signatures:
        expected = hmac.new(
            previous_secret.encode('utf-8'),
            message.encode('utf-8'),
            hashlib.sha256
        ).hexdigest()
        if hmac.compare_digest(expected, signatures['v0']):
            return True
    
    return False
```

### Example (Node.js)

```javascript
const crypto = require('crypto');

function verifySignature(payloadBody, signatureHeader, currentSecret, previousSecret = null) {
    /**
     * Verify webhook signature supporting dual-signature format during rotation.
     * 
     * @param {string} payloadBody - Raw request body as string
     * @param {string} signatureHeader - Value of X-Signature header
     * @param {string} currentSecret - Current webhook secret
     * @param {string|null} previousSecret - Previous webhook secret (optional)
     * @returns {boolean} True if signature is valid
     */
    // Parse header: t=<timestamp>,v1=<sig1>[,v0=<sig0>]
    const parts = signatureHeader.split(',');
    const timestamp = parts[0].split('=')[1];
    
    // Extract all signatures
    const signatures = {};
    for (let i = 1; i < parts.length; i++) {
        const [key, value] = parts[i].split('=');
        signatures[key] = value;
    }
    
    // Verify timestamp is recent (within 5 minutes)
    const currentTime = Math.floor(Date.now() / 1000);
    if (Math.abs(currentTime - parseInt(timestamp)) > 300) {
        return false;
    }
    
    // Compute expected signature
    const message = `${timestamp}.${payloadBody}`;
    
    // Check v1 (current secret)
    if (signatures.v1) {
        const expected = crypto
            .createHmac('sha256', currentSecret)
            .update(message)
            .digest('hex');
        if (crypto.timingSafeEqual(Buffer.from(expected), Buffer.from(signatures.v1))) {
            return true;
        }
    }
    
    // Check v0 (previous secret) if provided
    if (previousSecret && signatures.v0) {
        const expected = crypto
            .createHmac('sha256', previousSecret)
            .update(message)
            .digest('hex');
        if (crypto.timingSafeEqual(Buffer.from(expected), Buffer.from(signatures.v0))) {
            return true;
        }
    }
    
    return false;
}
```

## Secret Management

### Creating a Subscription

When creating a subscription, a secure random secret is automatically generated and returned:

```http
POST /api/WebhookManagement/subscriptions
Content-Type: application/json

{
  "callbackUrl": "https://example.com/webhook",
  "eventTypes": ["order.created", "order.updated"]
}
```

Response:
```json
{
  "id": "...",
  "callbackUrl": "https://example.com/webhook",
  "eventTypes": ["order.created", "order.updated"],
  "currentSecret": "a1b2c3d4e5f6...",
  "active": true,
  "createdAt": "2024-07-24T10:00:00Z",
  "retryPolicy": { ... }
}
```

**Important**: The `currentSecret` is only shown once in the response. Store it securely!


### Providing Your Own Secret

You can provide your own secret during subscription creation:

```http
POST /api/WebhookManagement/subscriptions
Content-Type: application/json

{
  "callbackUrl": "https://example.com/webhook",
  "eventTypes": ["order.created"],
  "secret": "my-very-secure-secret-12345"
}
```

The secret must be at least 16 characters long.

### Rotating Secrets

To rotate a secret:

```http
POST /api/WebhookManagement/subscriptions/{id}/rotate-secret
```

This generates a new secret and keeps the old one active for backward compatibility. The response contains only the new secret:

```json
{
  "secret": "new-secret-value"
}
```

**Important**: Update your webhook endpoint to use the new secret within 24 hours. During this 24-hour grace period, webhook deliveries will include signatures from **both** the new (`v1`) and old (`v0`) secrets. After 24 hours, only the new secret signature (`v1`) will be included.


### Retrieving the Current Secret

To retrieve the current secret for a subscription:

```http
GET /api/WebhookManagement/subscriptions/{id}/secret
```

Response:
```json
{
  "secret": "current-secret-value"
}
```

## Security Considerations

1. **Always verify signatures**: Never trust webhook payloads without verifying the signature
2. **Use HTTPS**: Ensure your webhook endpoint uses HTTPS to prevent interception
3. **Store secrets securely**: Treat webhook secrets like API keys - store them encrypted
4. **Rotate periodically**: Regularly rotate secrets to maintain security
5. **Validate timestamps**: Check that timestamps are recent to prevent replay attacks
6. **Use constant-time comparison**: When verifying signatures to prevent timing attacks

## Error Handling

If signature verification fails, the webhook delivery should be rejected with an appropriate HTTP 401 Unauthorized status.

## Testing

You can test signature verification using the following test payload and secret:

```json
{
  "eventType": "test",
  "timestamp": "2024-07-24T10:00:00Z",
  "data": { "message": "Test event" },
  "retryCount": 0,
  "signedAt": 1721781600
}
```

With secret `test-secret-1234567890` and timestamp `1721781600`, the signature would be:

```
t=1721781600,v1=3f7e3b2e8f5a9c1d4b6e7f8a9b0c1d2e3f4a5b6c7d8e9f0a1b2c3d4e5f6a7b8
```

### Testing During Secret Rotation

During the 24-hour rotation grace period, the header includes both signatures:

```
t=1721781600,v1=<new_secret_signature>,v0=<previous_secret_signature>
```

Receivers should verify against **either** signature during this period.
