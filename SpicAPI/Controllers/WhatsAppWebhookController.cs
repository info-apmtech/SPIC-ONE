using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SPIC.WhatsApp.Interfaces;
using SPIC.WhatsApp.Models;

namespace SpicAPI.Controllers
{
    /// <summary>
    /// Meta WhatsApp webhook endpoint. Anonymous by design (Meta calls it): the GET handshake is
    /// protected by WhatsApp:WebhookVerifyToken and the POST by the X-Hub-Signature-256 check when
    /// WhatsApp:AppSecret is set. All business logic lives in SPIC.WhatsApp; this controller only
    /// maps HTTP in and out.
    /// </summary>
    [AllowAnonymous]
    [ApiController]
    [Route("api/whatsapp/webhook")]
    public class WhatsAppWebhookController(
        IWhatsAppWebhookService webhookService,
        ILogger<WhatsAppWebhookController> logger) : ControllerBase
    {
        private readonly IWhatsAppWebhookService _webhookService = webhookService;
        private readonly ILogger<WhatsAppWebhookController> _logger = logger;

        [HttpGet]
        public IActionResult VerifyWebhook(
            [FromQuery(Name = "hub.mode")] string? mode,
            [FromQuery(Name = "hub.verify_token")] string? verifyToken,
            [FromQuery(Name = "hub.challenge")] string? challenge)
        {
            var result = _webhookService.Verify(mode, verifyToken, challenge);
            return result.Success ? Content(result.Challenge!, "text/plain") : Unauthorized();
        }

        [HttpPost]
        public async Task<IActionResult> ReceiveWebhook(CancellationToken cancellationToken)
        {
            // The signature is computed over the exact raw bytes, so read the body as text first.
            string rawBody;
            using (var reader = new StreamReader(Request.Body))
                rawBody = await reader.ReadToEndAsync(cancellationToken);

            var signature = Request.Headers["X-Hub-Signature-256"].FirstOrDefault();

            WhatsAppWebhookResult result;
            try
            {
                result = await _webhookService.ProcessAsync(rawBody, signature, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return StatusCode(StatusCodes.Status499ClientClosedRequest);
            }
            catch (Exception ex)
            {
                // 500 makes Meta retry the delivery.
                _logger.LogError(ex, "WhatsApp webhook processing failed.");
                return StatusCode(StatusCodes.Status500InternalServerError);
            }

            return result.Outcome switch
            {
                WhatsAppWebhookOutcome.InvalidSignature => Unauthorized(),
                WhatsAppWebhookOutcome.MalformedPayload => BadRequest(),
                _ => Ok()
            };
        }
    }
}
