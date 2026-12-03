
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocuWareAdobeSignIntegration.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace DocuWareAdobeSignIntegration.Controllers;

[Authorize(AuthenticationSchemes =
    CookieAuthenticationDefaults.AuthenticationScheme)]
[Route("api/adobeconnection")]
public class AdobeConnectionController : Controller
{
    private const string StateCookieName = "AdobeConnection.OAuthState";
    private const int StateLifetimeMinutes = 10;
    private const int MaximumStateLength = 4096;
    private const int MaximumAuthorizationCodeLength = 8192;

    private readonly AdobeAuthService _authService;
    private readonly AdobeTokenStore _tokenStore;
    private readonly IDataProtector _stateProtector;
    private readonly ILogger<AdobeConnectionController> _logger;

    public AdobeConnectionController(
        AdobeAuthService authService,
        AdobeTokenStore tokenStore,
        IDataProtectionProvider protectionProvider,
        ILogger<AdobeConnectionController> logger)
    {
        _authService = authService;
        _tokenStore = tokenStore;
        _logger = logger;

        _stateProtector = protectionProvider.CreateProtector(
            "DocuWareAdobeSignIntegration.AdobeOAuthState.v1");
    }

    // ======================================================
    // Connect employee's Adobe Sign account
    // GET: /api/adobeconnection/connect
    // ======================================================

    [HttpGet("connect")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult Connect()
    {
        var userId = GetCurrentUserId();

        var statePayload = JsonSerializer.Serialize(new OAuthState
        {
            UserId = userId,
            CreatedUtc = DateTimeOffset.UtcNow
        });

        var protectedState = _stateProtector.Protect(statePayload);

        // Bind the OAuth state to the browser that initiated the flow.
        Response.Cookies.Append(
            StateCookieName,
            protectedState,
            new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Lax,
                IsEssential = true,
                MaxAge = TimeSpan.FromMinutes(StateLifetimeMinutes),
                Path = "/api/adobeconnection/callback"
            });

        var authorizationUrl =
            _authService.BuildAuthorizationUrl(protectedState);

        _logger.LogInformation(
            "Starting Adobe Sign authorization.");

        return Redirect(authorizationUrl);
    }

    // ======================================================
    // Adobe Sign OAuth callback
    // GET: /api/adobeconnection/callback
    // ======================================================

    [AllowAnonymous]
    [HttpGet("callback")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Callback(
        [FromQuery] string? code,
        [FromQuery] string? state,
        [FromQuery] string? error,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store, no-cache";
        Response.Headers.Pragma = "no-cache";

        if (!string.IsNullOrWhiteSpace(error))
        {
            DeleteStateCookie();

            _logger.LogWarning(
                "Adobe Sign authorization was declined or rejected.");

            return BadRequest(
                "Adobe Sign authorization was declined or failed.");
        }

        if (string.IsNullOrWhiteSpace(code) ||
            string.IsNullOrWhiteSpace(state))
        {
            DeleteStateCookie();

            _logger.LogWarning(
                "Adobe Sign callback did not contain the required parameters.");

            return BadRequest(
                "The Adobe authorization response is incomplete.");
        }

        if (code.Length > MaximumAuthorizationCodeLength ||
            state.Length > MaximumStateLength)
        {
            DeleteStateCookie();

            return BadRequest(
                "The Adobe authorization response is invalid.");
        }

        // Verify that the callback belongs to the browser
        // that originally initiated the OAuth connection.
        if (!Request.Cookies.TryGetValue(
                StateCookieName,
                out var cookieState) ||
            string.IsNullOrWhiteSpace(cookieState) ||
            !FixedTimeEquals(cookieState, state))
        {
            DeleteStateCookie();

            _logger.LogWarning(
                "Adobe Sign OAuth browser state validation failed.");

            return BadRequest(
                "Adobe Sign authorization state validation failed. Please try connecting again.");
        }

        // Consume the cookie so the same browser state cannot
        // be reused for another callback.
        DeleteStateCookie();

        OAuthState? stateData;

        try
        {
            var payload = _stateProtector.Unprotect(state);

            stateData = JsonSerializer.Deserialize<OAuthState>(payload);
        }
        catch (Exception ex) when (
            ex is CryptographicException ||
            ex is JsonException)
        {
            _logger.LogWarning(
                "Adobe Sign callback contained invalid or expired OAuth state.");

            return BadRequest(
                "The Adobe authorization state is invalid or expired.");
        }

        var now = DateTimeOffset.UtcNow;

        if (stateData == null ||
            string.IsNullOrWhiteSpace(stateData.UserId) ||
            stateData.CreatedUtc == default ||
            stateData.CreatedUtc < now.AddMinutes(-StateLifetimeMinutes) ||
            stateData.CreatedUtc > now.AddMinutes(1))
        {
            return BadRequest(
                "The Adobe authorization state is invalid or expired.");
        }

        // The employee ID comes from the protected state,
        // not from a callback query parameter.
        var employeeId = stateData.UserId;

        // If an authenticated cookie is present, ensure it belongs
        // to the employee who initiated the connection.
        if (User.Identity?.IsAuthenticated == true)
        {
            var currentUserId =
                User.FindFirstValue(ClaimTypes.NameIdentifier) ??
                User.FindFirstValue("sub");

            if (string.IsNullOrWhiteSpace(currentUserId) ||
                !string.Equals(
                    employeeId,
                    currentUserId,
                    StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "Adobe Sign OAuth callback user validation failed.");

                return BadRequest(
                    "The Adobe authorization does not belong to the current employee.");
            }
        }

        try
        {
            // Exchange the authorization code for Adobe tokens.
            var token = await _authService.ExchangeCodeForTokenAsync(
                code,
                cancellationToken);

            if (string.IsNullOrWhiteSpace(token.AccessToken))
            {
                throw new InvalidOperationException(
                    "Adobe Sign did not return an access token.");
            }

            // Resolve the employee's Adobe API access point.
            var apiAccessPoint = token.ApiAccessPoint;

            if (string.IsNullOrWhiteSpace(apiAccessPoint))
            {
                apiAccessPoint = await _authService.GetBaseUriAsync(
                    token.AccessToken,
                    cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(apiAccessPoint))
            {
                throw new InvalidOperationException(
                    "Adobe Sign did not provide a valid API access point.");
            }

            // Store encrypted tokens against this employee's DocuWare ID.
            await _tokenStore.SaveAsync(
                employeeId,
                token,
                apiAccessPoint,
                cancellationToken);

            _logger.LogInformation(
                "Adobe Sign connection successfully saved for an employee.");

            return Content(
                "Adobe Sign connected successfully. Your encrypted tokens have been saved.");
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Adobe Sign connection callback failed.");

            return StatusCode(
                StatusCodes.Status500InternalServerError,
                "Adobe Sign connection failed. Please try again or contact your administrator.");
        }
    }

    // ======================================================
    // Disconnect employee's Adobe Sign account
    // POST: /api/adobeconnection/disconnect
    // ======================================================

    [HttpPost("disconnect")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Disconnect(
        CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();

        await _tokenStore.DeleteAsync(
            userId,
            cancellationToken);

        _logger.LogInformation(
            "Adobe Sign connection removed for an employee.");

        return Content(
            "Your Adobe Sign connection has been removed.");
    }

    // ======================================================
    // Delete OAuth state cookie
    // ======================================================

    private void DeleteStateCookie()
    {
        Response.Cookies.Delete(
            StateCookieName,
            new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Lax,
                Path = "/api/adobeconnection/callback"
            });
    }

    // ======================================================
    // Constant-time comparison for OAuth state
    // ======================================================

    private static bool FixedTimeEquals(
        string first,
        string second)
    {
        var firstBytes = Encoding.UTF8.GetBytes(first);
        var secondBytes = Encoding.UTF8.GetBytes(second);

        return firstBytes.Length == secondBytes.Length &&
               CryptographicOperations.FixedTimeEquals(
                   firstBytes,
                   secondBytes);
    }

    // ======================================================
    // Get authenticated DocuWare employee ID
    // ======================================================

    private string GetCurrentUserId()
    {
        var userId =
            User.FindFirstValue(ClaimTypes.NameIdentifier) ??
            User.FindFirstValue("sub");

        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new UnauthorizedAccessException(
                "Unable to identify the current DocuWare employee.");
        }

        return userId;
    }

    // ======================================================
    // Protected OAuth state model
    // ======================================================

    private sealed class OAuthState
    {
        public string UserId { get; set; } = string.Empty;

        public DateTimeOffset CreatedUtc { get; set; }
    }
}
