using BrightTime.Api;
using BrightTime.Api.Analytics;
using BrightTime.Api.Applications;
using BrightTime.Api.Attendance;
using BrightTime.Api.Auth;
using BrightTime.Api.Consent;
using BrightTime.Api.Decisions;
using BrightTime.Api.Family;
using BrightTime.Api.Forms;
using BrightTime.Api.Groups;
using BrightTime.Api.Integrations;
using BrightTime.Api.Landscape;
using BrightTime.Api.Learning;
using BrightTime.Api.Me;
using BrightTime.Api.Messaging;
using BrightTime.Api.Notifications;
using BrightTime.Api.Payments;
using BrightTime.Api.Public;
using BrightTime.Api.Reports;
using BrightTime.Api.Workforce;
using BrightTime.Hosting.Auditing;
using BrightTime.Hosting.Auth;
using BrightTime.Hosting.Health;
using BrightTime.Hosting.Security;
using BrightTime.Hosting.Tenancy;

// The API host: the mobile app's surface (docs/plan/05). JSON only, bearer tokens, and the
// same tenancy, audit and row-level security as the web host.
WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.Services.AddBrightTimeApi(builder.Configuration, builder.Environment);

WebApplication app = builder.Build();

// First: everything after it needs the real client address and scheme.
app.UseClientNetwork();
// The headers on everything (D153): JSON, files and pictures that nothing may run, frame or refer from.
app.UseSecurityHeaders(new SecurityHeaderOptions { ReferrerPolicy = "no-referrer", ContentSecurityPolicy = SecurityHeaders.ApiContentSecurityPolicy });
app.UseExceptionHandler();
app.UseStatusCodePages();
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

// Probes come to the container over plain HTTP; a redirect is not an answer.
app.UseWhen(context => !HostTenancy.IsHealthProbe(context.Request), branch => branch.UseHttpsRedirection());

app.UseMiddleware<ApiTenantMiddleware>();
app.UseMiddleware<BrightTime.Api.Public.ApiKeyMiddleware>();
app.UseRateLimiter();
app.UseAuthentication();
app.UseMiddleware<ActorMiddleware>();
// After the actor, whose own language is one of the choices; before anything is written.
app.UseMiddleware<ApiLocaleMiddleware>();
app.UseAuthorization();
app.UseMiddleware<AuditFlushMiddleware>();

app.MapBrightTimeHealth();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi("/api/v1/openapi.json");
}

RouteGroupBuilder v1 = app.MapGroup("/api/v1").WithClearanceReasons();
v1.MapTokenEndpoints();
v1.MapPasskeyEndpoints();
v1.MapExternalEndpoints();
v1.MapRegistrationEndpoints();
v1.MapPasswordEndpoints();
v1.MapMeEndpoints();
v1.MapTermsEndpoints();
v1.MapPublicEndpoints();
v1.MapGeocodeEndpoints();
v1.MapCalendarFeedEndpoints();
v1.MapConsentEndpoints();
v1.MapMeFinderEndpoints();
v1.MapNotificationEndpoints();
v1.MapTextEndpoints();
v1.MapEmailEndpoints();
v1.MapFamilyEndpoints();
v1.MapFormEndpoints();
v1.MapEligibilityEndpoints();
v1.MapApplicationEndpoints();
v1.MapWaiverEndpoints();
v1.MapDecisionEndpoints();
v1.MapAttendanceEndpoints();
v1.MapDeviceEndpoints();
v1.MapMessagingEndpoints();
v1.MapSpaceEndpoints();
v1.MapShowcaseEndpoints();
v1.MapMentorEndpoints();
v1.MapTrainingEndpoints();
v1.MapGigEndpoints();
v1.MapHoursEndpoints();
v1.MapCurriculumEndpoints();
v1.MapAssetEndpoints();
v1.MapFieldEndpoints();
v1.MapSurveyEndpoints();
v1.MapSupplyEndpoints();
v1.MapDashboardEndpoints();
v1.MapApiClientEndpoints();
v1.MapWidgetEndpoints();
v1.MapDistrictEndpoints();
v1.MapIncidentEndpoints();
v1.MapPaymentEndpoints();
v1.MapReportEndpoints();
v1.MapPortfolioEndpoints();
v1.MapBadgeEndpoints();
v1.MapPlaylistEndpoints();
v1.MapLearnerRecordEndpoints();
v1.MapRecordLogEndpoints();
v1.MapSubjectRequestEndpoints();
v1.MapScheduleEndpoints();

await app.RunAsync().ConfigureAwait(false);

/// <summary>The API host's entry point, named for tests.</summary>
public partial class Program;
