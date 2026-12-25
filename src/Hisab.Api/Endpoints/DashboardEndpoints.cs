using Hisab.Api.Auth;
using Hisab.Infrastructure;

namespace Hisab.Api.Endpoints;

/// The money picture in one call: what was ordered, what the gateway
/// captured and charged, what matched, what landed in the bank, and
/// what is still at risk in the exceptions inbox.
public static class DashboardEndpoints
{
    public static void MapDashboardEndpoints(this WebApplication app)
    {
        app.MapGet("/api/workspaces/{workspaceId:guid}/dashboard",
            async (Guid workspaceId, HttpContext http,
                IAuthStore auth, DashboardStore store, CancellationToken ct) =>
            {
                var caller = await WorkspaceAccess.RequireMemberAsync(auth, workspaceId, http, ct);
                if (caller.Error is not null) return caller.Error;
                var d = await store.GetAsync(workspaceId, ct);
                return Results.Ok(new
                {
                    orders = new { count = d.OrderCount, valuePaise = d.OrderValuePaise },
                    payments = new
                    {
                        capturedCount = d.CapturedPaymentCount,
                        grossPaise = d.GrossPaise, feePaise = d.FeePaise,
                        gstPaise = d.GstPaise, tdsPaise = d.TdsPaise,
                        netPaise = d.GrossPaise - d.FeePaise - d.GstPaise - d.TdsPaise
                    },
                    matching = new
                    {
                        matchedPaymentCount = d.MatchedPaymentCount,
                        matchedValuePaise = d.MatchedValuePaise,
                        // Match items carry net value, so the denominator
                        // is net captured (gross - fee - GST - TDS).
                        matchedPercentByValue = d.GrossPaise - d.FeePaise - d.GstPaise - d.TdsPaise == 0
                            ? 0m
                            : Math.Round(100m * d.MatchedValuePaise
                                / (d.GrossPaise - d.FeePaise - d.GstPaise - d.TdsPaise), 2)
                    },
                    settlements = new
                    {
                        count = d.SettlementCount, settledCount = d.SettledCount,
                        settledAmountPaise = d.SettledAmountPaise,
                        expectedAmountPaise = d.ExpectedAmountPaise
                    },
                    bankCredits = new
                    {
                        count = d.BankCreditCount, amountPaise = d.BankCreditAmountPaise
                    },
                    exceptions = new
                    {
                        openCount = d.OpenExceptionCount,
                        openAmountPaise = d.OpenExceptionAmountPaise,
                        oldestOpenAgeDays = d.OldestOpenExceptionAt is null ? (int?)null
                            : Math.Max(0, (int)(DateTimeOffset.UtcNow
                                - d.OldestOpenExceptionAt.Value).TotalDays)
                    },
                    files = new { processedCount = d.ProcessedFileCount }
                });
            })
            .WithTags("Dashboard").RequireAuthorization();
    }
}
