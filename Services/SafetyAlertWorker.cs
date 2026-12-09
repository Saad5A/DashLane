using DashLane.Data;
using Microsoft.EntityFrameworkCore;

namespace DashLane.Services;

public sealed class SafetyAlertWorker(IServiceScopeFactory scopes, IConfiguration configuration,
    ILogger<SafetyAlertWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var staffAddress = configuration["Operations:SafetyEmail"];
        if (staffAddress != null && !MembershipService.IsValidEmail(staffAddress)) staffAddress = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var mail = scope.ServiceProvider.GetRequiredService<AccountMail>();
                if (!mail.IsConfigured) return;
                var db = scope.ServiceProvider.GetRequiredService<DashLaneContext>();
                var reports = await db.TripIncidents.Where(report => report.IsSos && report.ResolvedUtc == null &&
                    report.Text != "Simulated emergency contact notification" &&
                    ((staffAddress != null && report.AlertSentUtc == null) ||
                     (report.ContactEmail != null && report.ContactAlertSentUtc == null)))
                    .OrderBy(report => report.Id).Take(10).ToListAsync(stoppingToken);
                foreach (var report in reports)
                {
                    if (report.AlertSentUtc == null && staffAddress != null &&
                        await DeliverAsync(mail, staffAddress, report.Id,
                            $"Report #{report.Id} needs review. Sign in and open DashLane Operations for details.", stoppingToken))
                    {
                        report.AlertSentUtc = DateTime.UtcNow;
                    }
                    if (report.ContactAlertSentUtc == null && report.ContactEmail != null)
                    {
                        var reporter = await db.Members.FindAsync([report.ReporterId], stoppingToken);
                        if (reporter?.EmergencyContactEmail == report.ContactEmail &&
                            await DeliverAsync(mail, report.ContactEmail, report.Id,
                                $"{reporter.FullName} listed you as an emergency contact and requested an alert during a DashLane trip. Please contact them directly. If you believe they are in immediate danger, contact emergency services.", stoppingToken))
                        {
                            report.ContactAlertSentUtc = DateTime.UtcNow;
                            report.ContactEmail = null;
                        }
                        else if (reporter?.EmergencyContactEmail != report.ContactEmail)
                        {
                            report.ContactEmail = null;
                        }
                    }
                    await db.SaveChangesAsync(stoppingToken);
                }
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "Could not process urgent reports. Reports remain queued.");
            }
        }
    }

    private async Task<bool> DeliverAsync(AccountMail mail, string address, int reportId, string body, CancellationToken ct)
    {
        try
        {
            await mail.SendAsync(address, "DashLane urgent safety report", body, ct);
            return true;
        }
        catch (System.Net.Mail.SmtpException)
        {
            logger.LogWarning("Safety email for report {ReportId} failed and remains queued.", reportId);
            return false;
        }
    }
}
