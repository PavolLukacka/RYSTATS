using NestStats2.Models;

namespace NestStats2.Services;

public interface IEnergyDashboardService
{
    Task<DashboardData> GetDashboardAsync(string? snNumber, DateTime? day, int hoursBack, CancellationToken cancellationToken = default);

    Task<LiveSnapshot?> GetLiveSnapshotAsync(string snNumber, CancellationToken cancellationToken = default);
}
