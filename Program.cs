
using System;
using System.IO;
using System.Security.Claims;
using System.Threading.Tasks;

using DocuWareAdobeSignIntegration.Data;
using DocuWareAdobeSignIntegration.Models;
using DocuWareAdobeSignIntegration.Services;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// ======================================================
// APPLICATION CONFIGURATION
// ======================================================

var builder = WebApplication.CreateBuilder(args);

var configuration = builder.Configuration;
var environment = builder.Environment;

// Do not expose the Kestrel server version in responses.
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
});

// ======================================================
// CONFIGURATION HELPERS
// ======================================================

string GetRequiredConfiguration(string key)
{
    var value = configuration[key];

    if (string.IsNullOrWhiteSpace(value))
    {
        throw new InvalidOperationException(
            $"Missing or empty configuration: {key}");
    }

    return value.Trim();
}

string ResolveApplicationPath(string path)
{
    if (string.IsNullOrWhiteSpace(path))
    {
        throw new ArgumentException(
            "The configured application path cannot be empty.",
            nameof(path));
    }

    return Path.GetFullPath(
        Path.IsPathRooted(path)
            ? path
            : Path.Combine(environment.ContentRootPath, path));
}

void ValidateHttpsUri(string value, string settingName)
{
    if (!Uri.TryCreate(
            value,
            UriKind.Absolute,
            out var uri) ||
        !string.Equals(
            uri.Scheme,
            Uri.UriSchemeHttps,
            StringComparison.OrdinalIgnoreCase))
    {
        throw new InvalidOperationException(
            $"{settingName} must be a valid absolute HTTPS URL.");
    }
}

// Prevent databases, encryption keys and signed PDFs from
// accidentally being placed in the publicly accessible wwwroot.

bool IsInsideDirectory(string candidatePath, string directoryPath)
{
    var candidate = Path.GetFullPath(candidatePath);
    var root = Path.GetFullPath(directoryPath);

    var relative = Path.GetRelativePath(root, candidate);

    return
        relative == "." ||
        (
            !Path.IsPathRooted(relative) &&
            relative != ".." &&
            !relative.StartsWith(
                ".." + Path.DirectorySeparatorChar,
                StringComparison.Ordinal) &&
            !relative.StartsWith(
                ".." + Path.AltDirectorySeparatorChar,
                StringComparison.Ordinal)
        );
}

var webRootPath = Path.GetFullPath(
    environment.WebRootPath ??
    Path.Combine(environment.ContentRootPath, "wwwroot"));

void EnsureOutsideWebRoot(
    string path,
    string settingName)
{
    if (IsInsideDirectory(path, webRootPath))
    {
        throw new InvalidOperationException(
            $"{settingName} must be stored outside the public wwwroot directory. " +
            $"Configured path: {path}");
    }
}

// ======================================================
// DOCUWARE OAUTH CONFIGURATION
// ======================================================

var docuWareAuthority =
    GetRequiredConfiguration("DocuWare:Authority");

var docuWareClientId =
    GetRequiredConfiguration("DocuWare:ClientId");

var docuWareClientSecret =
    GetRequiredConfiguration("DocuWare:ClientSecret");

var docuWareOrganization =
    GetRequiredConfiguration("DocuWare:Organization");

ValidateHttpsUri(
    docuWareAuthority,
    "DocuWare:Authority");

var configuredScope =
    configuration["DocuWare:Scope"];

var docuWareScope =
    string.IsNullOrWhiteSpace(configuredScope)
        ? "docuware.platform openid dwprofile offline_access"
        : configuredScope.Trim();

var docuWareRedirectUri =
    environment.IsDevelopment()
        ? configuration["DocuWare:LocalRedirectUri"]
            ?? "https://localhost:7075/api/docuware/callback"
        : GetRequiredConfiguration("DocuWare:RedirectUri");

ValidateHttpsUri(
    docuWareRedirectUri,
    environment.IsDevelopment()
        ? "DocuWare:LocalRedirectUri"
        : "DocuWare:RedirectUri");

// ======================================================
// CONTROLLERS AND RAZOR PAGES
// ======================================================

builder.Services.AddControllers();

builder.Services.AddRazorPages(options =>
{
    // Explicitly protect important application pages.

    options.Conventions.AuthorizePage("/Index");

    options.Conventions.AuthorizeFolder("/FileCabinet");

    options.Conventions.AuthorizeFolder("/DocumentLayouts");

    // Public account pages.

    options.Conventions.AllowAnonymousToPage("/Account/Login");

    options.Conventions.AllowAnonymousToPage("/Account/Register");

    options.Conventions.AllowAnonymousToPage("/Account/AccessDenied");
});

// ======================================================
// GLOBAL AUTHORIZATION
// ======================================================

// Secure by default.
//
// All routed Razor Pages and controller endpoints require an
// authenticated user unless explicitly marked [AllowAnonymous].
//
// This also protects newly created application endpoints.

builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy =
        new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .Build();
});

// ======================================================
// ANTI-FORGERY CONFIGURATION
// ======================================================

builder.Services.AddAntiforgery(options =>
{
    options.Cookie.Name =
        "__Host-DocuWareAdobeSign.AntiForgery";

    options.Cookie.HttpOnly = true;

    options.Cookie.SecurePolicy =
        CookieSecurePolicy.Always;

    options.Cookie.SameSite =
        SameSiteMode.Lax;

    options.Cookie.Path = "/";

    options.FormFieldName =
        "__RequestVerificationToken";
});

// ======================================================
// HSTS CONFIGURATION
// ======================================================

builder.Services.AddHsts(options =>
{
    options.MaxAge = TimeSpan.FromDays(365);

    // Only enable subdomains when all subdomains support HTTPS.
    options.IncludeSubDomains = false;

    options.Preload = false;
});

// ======================================================
// SWAGGER / OPENAPI
// ======================================================

builder.Services.AddEndpointsApiExplorer();

builder.Services.AddSwaggerGen();

// ======================================================
// DATA PROTECTION - PERSISTENT ENCRYPTION KEYS
// ======================================================

var configuredDataProtectionPath =
    configuration["DataProtection:KeysPath"];

var legacyDataProtectionPath =
    Path.Combine(
        environment.ContentRootPath,
        "App_Data",
        "DataProtection-Keys");

string dataProtectionPath;

if (!string.IsNullOrWhiteSpace(configuredDataProtectionPath))
{
    dataProtectionPath =
        ResolveApplicationPath(configuredDataProtectionPath);
}
else if (
    Directory.Exists(legacyDataProtectionPath) &&
    Directory.GetFiles(
        legacyDataProtectionPath,
        "*.xml").Length > 0)
{
    dataProtectionPath =
        Path.GetFullPath(legacyDataProtectionPath);
}
else if (environment.IsDevelopment())
{
    dataProtectionPath = Path.Combine(
        Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData),
        "DocuWareAdobeSignIntegration",
        "DataProtection-Keys");

    dataProtectionPath =
        Path.GetFullPath(dataProtectionPath);
}
else
{
    dataProtectionPath =
        Path.GetFullPath(legacyDataProtectionPath);
}

EnsureOutsideWebRoot(
    dataProtectionPath,
    "DataProtection:KeysPath");

Directory.CreateDirectory(dataProtectionPath);

builder.Services
    .AddDataProtection()
    .SetApplicationName("DocuWareAdobeSignIntegration")
    .PersistKeysToFileSystem(
        new DirectoryInfo(dataProtectionPath));

var startupLogger =
    LoggerFactory.Create(logging =>
    {
        logging.AddConsole();
        logging.AddDebug();
    }).CreateLogger("ApplicationStartup");

startupLogger.LogInformation(
    "Data Protection keys are stored at {KeyPath}.",
    dataProtectionPath);

if (!environment.IsDevelopment() &&
    string.IsNullOrWhiteSpace(configuredDataProtectionPath))
{
    startupLogger.LogWarning(
        "DataProtection:KeysPath is not configured. " +
        "Configure a persistent production storage location.");
}

// ======================================================
// DATABASE CONFIGURATION
// ======================================================

var configuredDatabasePath =
    configuration["Database:Path"];

var databasePath =
    string.IsNullOrWhiteSpace(configuredDatabasePath)
        ? Path.Combine(
            environment.ContentRootPath,
            "App_Data",
            "docuware-adobe-sign.db")
        : ResolveApplicationPath(configuredDatabasePath);

databasePath = Path.GetFullPath(databasePath);

EnsureOutsideWebRoot(
    databasePath,
    "Database:Path");

var databaseFolder =
    Path.GetDirectoryName(databasePath);

if (!string.IsNullOrWhiteSpace(databaseFolder))
{
    Directory.CreateDirectory(databaseFolder);
}

builder.Services.AddDbContext<ApplicationDbContext>(options =>
{
    options.UseSqlite(
        $"Data Source={databasePath}");
});

startupLogger.LogInformation(
    "Application database configured at {DatabasePath}.",
    databasePath);

// ======================================================
// HTTP CLIENT FACTORY
// ======================================================

builder.Services.AddHttpClient();

// ======================================================
// ADOBE SIGN CONFIGURATION
// ======================================================

builder.Services.Configure<AdobeSignSettings>(
    configuration.GetSection("AdobeSign"));

// ======================================================
// SIGNED DOCUMENT STORAGE CONFIGURATION
// ======================================================

var configuredFileCabinetPath =
    configuration["FileCabinet:StoragePath"];

var fileCabinetStoragePath =
    string.IsNullOrWhiteSpace(configuredFileCabinetPath)
        ? Path.Combine(
            environment.ContentRootPath,
            "App_Data",
            "SignedDocuments")
        : ResolveApplicationPath(configuredFileCabinetPath);

fileCabinetStoragePath =
    Path.GetFullPath(fileCabinetStoragePath);

// Signed documents must not be publicly accessible through wwwroot.

EnsureOutsideWebRoot(
    fileCabinetStoragePath,
    "FileCabinet:StoragePath");

Directory.CreateDirectory(fileCabinetStoragePath);

startupLogger.LogInformation(
    "Signed document storage configured at {StoragePath}.",
    fileCabinetStoragePath);

if (!environment.IsDevelopment() &&
    string.IsNullOrWhiteSpace(configuredFileCabinetPath))
{
    startupLogger.LogWarning(
        "FileCabinet:StoragePath is not configured. " +
        "Local signed-document storage may be ephemeral.");
}

// ======================================================
// AUTHENTICATION
// ======================================================

builder.Services
    .AddAuthentication(
        CookieAuthenticationDefaults.AuthenticationScheme)

    // ==================================================
    // APPLICATION AUTHENTICATION COOKIE
    // ==================================================

    .AddCookie(options =>
    {
        // __Host- cookies must be Secure, use Path=/ and
        // must not specify a Domain attribute.

        options.Cookie.Name =
            "__Host-DocuWareAdobeSign.Auth";

        options.Cookie.Path = "/";

        options.Cookie.HttpOnly = true;

        options.Cookie.SecurePolicy =
            CookieSecurePolicy.Always;

        options.Cookie.SameSite =
            SameSiteMode.Lax;

        options.Cookie.IsEssential = true;

        options.LoginPath =
            "/Account/Login";

        options.ReturnUrlParameter =
            "returnUrl";

        options.AccessDeniedPath =
            "/Account/AccessDenied";

        options.SlidingExpiration = true;

        options.ExpireTimeSpan =
            TimeSpan.FromHours(8);
    })

    // ==================================================
    // DOCUWARE OPENID CONNECT
    // ==================================================

    .AddOpenIdConnect("DocuWare", options =>
    {
        options.SignInScheme =
            CookieAuthenticationDefaults.AuthenticationScheme;

        options.Authority =
            docuWareAuthority.TrimEnd('/');

        options.ClientId =
            docuWareClientId;

        options.ClientSecret =
            docuWareClientSecret;

        // Authorization Code flow.
        options.ResponseType = "code";

        // Require PKCE.
        options.UsePkce = true;

        options.CallbackPath =
            "/api/docuware/callback";

        // Existing Dashboard functionality currently
        // retrieves the DocuWare access token using
        // HttpContext.GetTokenAsync("access_token").
        //
        // Retain token saving until that code is migrated
        // to use DocuWareTokenStore directly.
        options.SaveTokens = true;

        options.RequireHttpsMetadata = true;

        options.Scope.Clear();

        foreach (var scope in docuWareScope.Split(
            ' ',
            StringSplitOptions.RemoveEmptyEntries))
        {
            options.Scope.Add(scope);
        }

        options.GetClaimsFromUserInfoEndpoint = true;

        options.ClaimActions.MapUniqueJsonKey(
            "username",
            "username");

        options.ClaimActions.MapUniqueJsonKey(
            "preferred_username",
            "preferred_username");

        // Do not attach the custom LoggingHandler to the OAuth
        // backchannel. Authorization codes and tokens must not
        // be exposed through HTTP request/response logging.

        options.Events.OnRedirectToIdentityProvider =
            context =>
            {
                context.ProtocolMessage.AcrValues =
                    $"tenant:{docuWareOrganization}";

                context.ProtocolMessage.RedirectUri =
                    docuWareRedirectUri;

                return Task.CompletedTask;
            };

        // ----------------------------------------------
        // SAVE EMPLOYEE DOCUWARE OAUTH TOKENS
        // ----------------------------------------------

        options.Events.OnTicketReceived =
            async context =>
            {
                var logger =
                    context.HttpContext.RequestServices
                        .GetRequiredService<ILogger<Program>>();

                var userId =
                    context.Principal?
                        .FindFirst(ClaimTypes.NameIdentifier)?.Value
                    ?? context.Principal?
                        .FindFirst("sub")?.Value;

                if (string.IsNullOrWhiteSpace(userId))
                {
                    throw new InvalidOperationException(
                        "DocuWare login succeeded, but the employee user ID could not be identified.");
                }

                var properties = context.Properties;

                if (properties == null)
                {
                    throw new InvalidOperationException(
                        "DocuWare authentication properties were not returned.");
                }

                var accessToken =
                    properties.GetTokenValue("access_token");

                var refreshToken =
                    properties.GetTokenValue("refresh_token");

                var expiresAt =
                    properties.GetTokenValue("expires_at");

                if (string.IsNullOrWhiteSpace(accessToken))
                {
                    throw new InvalidOperationException(
                        "DocuWare did not return an access token.");
                }

                if (string.IsNullOrWhiteSpace(refreshToken))
                {
                    throw new InvalidOperationException(
                        "DocuWare did not return a refresh token. " +
                        "Check offline_access and the DocuWare App Registration.");
                }

                DateTime expiresUtc;

                if (DateTimeOffset.TryParse(
                    expiresAt,
                    out var parsedExpiry))
                {
                    expiresUtc =
                        parsedExpiry.UtcDateTime;
                }
                else
                {
                    expiresUtc =
                        DateTime.UtcNow.AddMinutes(55);

                    logger.LogWarning(
                        "DocuWare token expiry was unavailable. " +
                        "Using a 55-minute fallback.");
                }

                var tokenStore =
                    context.HttpContext.RequestServices
                        .GetRequiredService<DocuWareTokenStore>();

                await tokenStore.SaveAsync(
                    userId,
                    accessToken,
                    refreshToken,
                    expiresUtc,
                    context.HttpContext.RequestAborted);

                logger.LogInformation(
                    "DocuWare OAuth tokens saved for employee {UserId}.",
                    userId);

                // Keep the tokens in the protected authentication
                // ticket for compatibility with the existing
                // Dashboard GetTokenAsync implementation.
                //
                // We will remove this dependency in a later step
                // by using DocuWareTokenStore in the Dashboard.

                if (string.IsNullOrWhiteSpace(context.ReturnUri) ||
                    context.ReturnUri.Contains(
                        "/Account/Login",
                        StringComparison.OrdinalIgnoreCase))
                {
                    context.ReturnUri = "/";
                }
            };

        // ----------------------------------------------
        // LOGIN FAILURE HANDLING
        // ----------------------------------------------

        options.Events.OnRemoteFailure =
            context =>
            {
                context.HandleResponse();

                var logger =
                    context.HttpContext.RequestServices
                        .GetRequiredService<ILogger<Program>>();

                logger.LogError(
                    context.Failure,
                    "DocuWare authentication failed.");

                context.Response.Redirect(
                    "/Account/Login?error=login_failed");

                return Task.CompletedTask;
            };
    });

// ======================================================
// ADOBE SIGN SERVICES
// ======================================================

builder.Services.AddHttpClient<AdobeAuthService>();

builder.Services.AddHttpClient<AdobeAgreementService>();

builder.Services.AddScoped<AdobeSignService>();

builder.Services.AddScoped<AdobeUserTokenService>();

builder.Services.AddScoped<AdobeTokenStore>();

// ======================================================
// ADOBE SIGN - SIGNED PDF STORAGE
// ======================================================

builder.Services.AddSingleton<
    IAdobeSignedPdfStorage,
    AdobeSignedPdfStorage>();

// ======================================================
// ADOBE SIGN - AGREEMENT STATUS AND ARCHIVING
// ======================================================

builder.Services.AddScoped<
    IAdobeAgreementArchiveService,
    AdobeAgreementArchiveService>();

// ======================================================
// DOCUWARE SERVICES
// ======================================================

builder.Services.AddHttpClient<DocuWareService>();

builder.Services.AddHttpClient<DocuWareAuthService>();

builder.Services.AddHttpClient<DocuWareDocumentService>();

// ======================================================
// DOCUMENT CONVERSION SERVICE
// ======================================================

// Uses LibreOffice for office/text files and img2pdf
// for JPG, PNG and TIFF images.

builder.Services.AddSingleton<DocumentConversionService>();

// ======================================================
// DOCUWARE PER-EMPLOYEE OAUTH TOKEN SERVICES
// ======================================================

builder.Services.AddScoped<DocuWareTokenStore>();

builder.Services.AddHttpClient<DocuWareOAuthTokenService>();

// ======================================================
// DYNAMIC PDF DOCUMENT LAYOUT SERVICES
// ======================================================

// Manages saved PDF templates, pages and field positions.
// Uses the request-scoped ApplicationDbContext.

builder.Services.AddScoped<DocumentLayoutService>();

// ======================================================
// BUILD APPLICATION
// ======================================================

var app = builder.Build();

// ======================================================
// HSTS
// ======================================================

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

// ======================================================
// SECURITY RESPONSE HEADERS
// ======================================================

app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        var headers = context.Response.Headers;

        // Prevent browsers from guessing response content types.
        headers["X-Content-Type-Options"] = "nosniff";

        // Restrict framing to the same origin.
        headers["X-Frame-Options"] = "SAMEORIGIN";

        // Limit information sent in the Referer header.
        headers["Referrer-Policy"] =
            "strict-origin-when-cross-origin";

        // Restrict browser features not required by this application.
        headers["Permissions-Policy"] =
            "camera=(), microphone=(), geolocation=()";

        // Prevent other sites from embedding this application.
        headers["Content-Security-Policy"] =
            "frame-ancestors 'self'";

        // Disable legacy cross-domain policy files.
        headers["X-Permitted-Cross-Domain-Policies"] =
            "none";

        return Task.CompletedTask;
    });

    await next();
});

// ======================================================
// HTTPS REDIRECTION
// ======================================================

// Apply HTTPS redirection in both Development and Production.
//
// When using a reverse proxy, configure forwarded headers
// or let the proxy handle HTTPS redirection to avoid loops.

app.UseHttpsRedirection();

// ======================================================
// STATIC FILES
// ======================================================

// Only public website assets belong in wwwroot.
// Signed PDFs, uploaded documents, database files and
// Data Protection keys must remain outside this directory.

app.UseStaticFiles();

// ======================================================
// SWAGGER / OPENAPI
// ======================================================

// Swagger remains available only in Development.

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();

    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint(
            "/swagger/v1/swagger.json",
            "DocuWare Adobe Sign Integration API V1");

        options.RoutePrefix = "swagger";

        options.DocumentTitle =
            "DocuWare Adobe Sign Integration";

        options.InjectStylesheet(
            "/swagger/custom.css");

        options.InjectJavascript(
            "/swagger/custom.js");
    });
}

// ======================================================
// ROUTING
// ======================================================

app.UseRouting();

// ======================================================
// AUTHENTICATION
// ======================================================

app.UseAuthentication();

// ======================================================
// ROOT URL REDIRECTION
// ======================================================

app.Use(async (context, next) =>
{
    if (context.Request.Path == "/" &&
        (context.User.Identity == null ||
         !context.User.Identity.IsAuthenticated))
    {
        context.Response.Redirect("/Account/Login");
        return;
    }

    await next();
});

// ======================================================
// AUTHORIZATION
// ======================================================

app.UseAuthorization();

// ======================================================
// ENDPOINT MAPPING
// ======================================================

app.MapRazorPages();

app.MapControllers();

// ======================================================
// RUN APPLICATION
// ======================================================

app.Run();
