using Microsoft.AspNetCore.Mvc;
using PaymentHub.Api.Infrastructure;
using PaymentHub.Application;

namespace PaymentHub.Api.Controllers;

[Route("api/webhooks")]
public class WebhooksController(IPaymentGateway gateway, WebhookInbox inbox, ILogger<WebhooksController> log) : ApiController
{
    /// <summary>
    /// Verify, store, acknowledge. No business logic runs here, so Stripe gets its 200 quickly
    /// and a slow or failing handler can never cause a redelivery storm.
    /// </summary>
    [HttpPost("stripe")]
    [RequestSizeLimit(1_000_000)]
    public async Task<IActionResult> Stripe(CancellationToken ct)
    {
        // The signature covers the exact bytes Stripe sent, so read the raw body rather than a bound model.
        using var reader = new StreamReader(Request.Body);
        var payload = await reader.ReadToEndAsync(ct);

        if (!gateway.VerifyWebhookSignature(payload, Request.Headers["Stripe-Signature"].ToString()))
        {
            log.LogWarning("Rejected webhook with an invalid signature");
            return BadRequest();
        }

        var result = await inbox.ReceiveAsync(payload, ct);
        return Ok(new { received = true, duplicate = result == InboxResult.Duplicate });
    }
}
