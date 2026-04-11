using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using NestStats2.Models;
using NestStats2.Services;

namespace NestStats2.Pages;

public sealed class IndexModel : PageModel
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IEnergyDashboardService _dashboardService;
    private readonly ILogger<IndexModel> _logger;

    public IndexModel(IEnergyDashboardService dashboardService, ILogger<IndexModel> logger)
    {
        _dashboardService = dashboardService;
        _logger = logger;
    }

    [BindProperty(SupportsGet = true)]
    public string? SnNumber { get; set; }

    [BindProperty(SupportsGet = true)]
    public DateTime? Day { get; set; }

    [BindProperty(SupportsGet = true)]
    public int HoursBack { get; set; } = 24;

    public DashboardData Dashboard { get; private set; } = new();

    public string DashboardJson { get; private set; } = "{}";

    public bool HasSystem => Dashboard.Systems.Count > 0 && !string.IsNullOrWhiteSpace(Dashboard.SelectedSnNumber);

    public string SelectedDayValue => Day?.ToString("yyyy-MM-dd") ?? string.Empty;

    public string RangeLabel =>
        $"{Dashboard.RangeStartLocal:dd.MM.yyyy HH:mm} - {Dashboard.RangeEndLocal:dd.MM.yyyy HH:mm}";

    public string LastSyncLabel =>
        Dashboard.InitialLive is null
            ? "Bez live telemetrie"
            : TimeZoneInfo.ConvertTime(Dashboard.InitialLive.time, TimeZoneInfo.Local).ToString("dd.MM.yyyy HH:mm:ss");

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        try
        {
            Dashboard = await _dashboardService.GetDashboardAsync(SnNumber, Day, HoursBack, cancellationToken);
            SnNumber = Dashboard.SelectedSnNumber;
            Day ??= Dashboard.SelectedDay;
            HoursBack = Dashboard.HoursBack;

            var bootstrap = new DashboardBootstrap
            {
                LiveEndpoint = Url.Page("/Index", "Live", new { snNumber = Dashboard.SelectedSnNumber }) ?? string.Empty,
                RefreshSeconds = 15,
                WattMaxKw = Dashboard.WattMaxKw,
                InstalledPvKw = Dashboard.InstalledPvKw,
                BatteryCapacityKwh = Dashboard.BatteryCapacityKwh,
                RelayChannelCount = 8,
                Charts = Dashboard.Charts,
                InitialLive = Dashboard.InitialLive
            };

            DashboardJson = JsonSerializer.Serialize(bootstrap, JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to build dashboard page");
            ModelState.AddModelError(string.Empty, "Dashboard sa nepodarilo načítať.");
            Dashboard = new DashboardData();
            DashboardJson = "{}";
        }
    }

    public async Task<IActionResult> OnGetLiveAsync(string snNumber, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(snNumber))
        {
            return BadRequest();
        }

        var live = await _dashboardService.GetLiveSnapshotAsync(snNumber, cancellationToken);
        if (live is null)
        {
            return new JsonResult(new LiveSnapshot
            {
                time = DateTimeOffset.UtcNow,
                relayCount = 0
            });
        }

        return new JsonResult(live);
    }
}
