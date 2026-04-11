using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;
using NestStats2.Models;

namespace NestStats2.Services;

public sealed class SupabaseEnergyDashboardService : IEnergyDashboardService
{
    private const int RelayChannelCount = 8;
    private const double DefaultRelayCapacityKw = 2.0;

    private readonly HttpClient _httpClient;
    private readonly DashboardCatalogOptions _catalog;
    private readonly ILogger<SupabaseEnergyDashboardService> _logger;
    private readonly TimeZoneInfo _timeZone;

    public SupabaseEnergyDashboardService(
        HttpClient httpClient,
        IOptions<SupabaseOptions> options,
        IOptions<DashboardCatalogOptions> catalogOptions,
        ILogger<SupabaseEnergyDashboardService> logger)
    {
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.Url) || string.IsNullOrWhiteSpace(settings.AnonKey))
        {
            throw new InvalidOperationException("Supabase configuration is missing. Fill Supabase:Url and Supabase:AnonKey.");
        }

        _httpClient = httpClient;
        _catalog = catalogOptions.Value ?? new DashboardCatalogOptions();
        _logger = logger;
        _timeZone = TimeZoneInfo.Local;

        _httpClient.BaseAddress = new Uri($"{settings.Url.TrimEnd('/')}/rest/v1/");
        _httpClient.DefaultRequestHeaders.Clear();
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _httpClient.DefaultRequestHeaders.Add("apikey", settings.AnonKey);
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.AnonKey);
    }

    public async Task<DashboardData> GetDashboardAsync(string? snNumber, DateTime? day, int hoursBack, CancellationToken cancellationToken = default)
    {
        var normalizedHoursBack = NormalizeHoursBack(hoursBack);
        var systems = await GetListAsync<SystemInfo>(
            "SYSTEM?select=sn_number,system_name,system_address&order=system_name.asc",
            cancellationToken);

        if (systems.Count == 0)
        {
            var now = DateTime.UtcNow;
            return new DashboardData
            {
                SelectedDay = day,
                HoursBack = normalizedHoursBack,
                SystemProfile = ResolveSystemProfile(null),
                InstalledPvKw = _catalog.DefaultSystemProfile.InstalledPvKw,
                BatteryCapacityKwh = _catalog.DefaultSystemProfile.BatteryCapacityKwh,
                WattMaxKw = _catalog.DefaultSystemProfile.WattMaxKw,
                RangeStartLocal = TimeZoneInfo.ConvertTimeFromUtc(now.AddHours(-normalizedHoursBack), _timeZone),
                RangeEndLocal = TimeZoneInfo.ConvertTimeFromUtc(now, _timeZone)
            };
        }

        var selectedSn = string.IsNullOrWhiteSpace(snNumber)
            ? systems[0].sn_number
            : snNumber.Trim();

        var selectedSystem = systems.FirstOrDefault(x => x.sn_number == selectedSn) ?? systems[0];
        selectedSn = selectedSystem.sn_number;
        var systemProfile = ResolveSystemProfile(selectedSn);
        var relayCapacityKw = ResolveRelayCapacityKw(systemProfile);

        var (fromUtc, toUtc) = BuildWindow(day, normalizedHoursBack);
        var statsFromUtc = DateTimeOffset.UtcNow.AddDays(-120);

        var fromStr = Uri.EscapeDataString(fromUtc.ToString("O"));
        var toStr = Uri.EscapeDataString(toUtc.ToString("O"));
        var statsFromStr = Uri.EscapeDataString(statsFromUtc.ToString("O"));

        var wattTask = GetListAsync<WattRouterInfo>(
            $"WATTROUTER_INFO?sn_number=eq.{selectedSn}&created_at=gte.{fromStr}&created_at=lt.{toStr}&order=created_at.asc&limit=4000",
            cancellationToken);
        var pvTask = GetListAsync<PvInformation>(
            $"PV_INFORMATION?sn_number=eq.{selectedSn}&created_at=gte.{fromStr}&created_at=lt.{toStr}&order=created_at.asc&limit=4000",
            cancellationToken);
        var batteryTask = GetListAsync<BatteryInformation>(
            $"BATTERY_INFORMATION?sn_number=eq.{selectedSn}&created_at=gte.{fromStr}&created_at=lt.{toStr}&order=created_at.asc&limit=4000",
            cancellationToken);
        var gridTask = GetListAsync<GridInformation>(
            $"GRID_INFORMATION?sn_number=eq.{selectedSn}&created_at=gte.{fromStr}&created_at=lt.{toStr}&order=created_at.asc&limit=4000",
            cancellationToken);
        var statsTask = GetListAsync<StatisticalInformation>(
            $"STATISTICAL_INFORMATION?sn_number=eq.{selectedSn}&timestamp=gte.{statsFromStr}&order=timestamp.asc&limit=2000",
            cancellationToken);

        await Task.WhenAll(wattTask, pvTask, batteryTask, gridTask, statsTask);

        var wattPoints = wattTask.Result;
        var wattPowerSeries = wattPoints.Select(x => ComputeWattPowerKw(x, relayCapacityKw)).ToArray();
        var pvPoints = pvTask.Result;
        var batteryPoints = batteryTask.Result;
        var gridPoints = gridTask.Result;
        var rawStats = statsTask.Result;

        var history = BuildHistory(rawStats);
        var latestStats = ResolveLatestStats(rawStats, day);
        var initialLive = await GetLiveSnapshotInternalAsync(selectedSn, systemProfile, relayCapacityKw, cancellationToken);

        var latestWatt = wattPoints.LastOrDefault();
        var latestGrid = gridPoints.LastOrDefault();
        var latestBattery = batteryPoints.LastOrDefault();

        var latestPvKw = initialLive?.pvTotal ?? SumLatestPvGroup(pvPoints);
        var latestGridKw = initialLive?.gridPower ?? latestGrid?.active_power_pcc_total ?? 0;
        var latestInverterKw = initialLive?.inverterPower ?? latestGrid?.active_power_output_total ?? 0;
        var latestBatteryKw = initialLive?.batteryPower ?? latestBattery?.power ?? 0;
        var latestWattKw = initialLive?.wattPowerKw ?? wattPowerSeries.LastOrDefault();
        var latestConsumptionKw = initialLive?.consumption ?? ComputeConsumptionKw(latestGridKw, latestInverterKw, latestPvKw, latestBatteryKw);
        var charts = BuildCharts(wattPoints, wattPowerSeries, pvPoints, batteryPoints, gridPoints, history, systemProfile);
        var timeline = charts.Timeline;

        var todayPv = latestStats?.pv_generation_today ?? 0;
        var todayConsumption = latestStats?.consumption_today ?? 0;
        var todayImport = latestStats?.purchase_today ?? 0;
        var todayExport = latestStats?.sell_today ?? 0;
        var todayBatteryCharge = latestStats?.battery_charge_today ?? 0;
        var todayBatteryDischarge = latestStats?.battery_discharge_today ?? 0;
        var todaySelfUse = Math.Max(0, todayPv - todayExport);
        var selfConsumptionPct = todayPv > 0 ? Math.Round(todaySelfUse / todayPv * 100, 1) : 0;
        var selfSufficiencyKwh = Math.Max(0, todayConsumption - todayImport);
        var selfSufficiencyPct = todayConsumption > 0 ? Math.Round(selfSufficiencyKwh / todayConsumption * 100, 1) : 0;
        var gridDependencyPct = todayConsumption > 0 ? Math.Round(todayImport / todayConsumption * 100, 1) : 0;
        var exportLossPct = todayPv > 0 ? Math.Round(todayExport / todayPv * 100, 1) : 0;
        var fullLoadHoursToday = systemProfile.InstalledPvKw > 0 ? Math.Round(todayPv / systemProfile.InstalledPvKw, 2) : 0;

        var avgWattKw = wattPowerSeries.Length > 0 ? Math.Round(wattPowerSeries.Average(), 2) : 0;
        var maxWattKw = timeline.Count > 0 ? Math.Round(timeline.Max(x => x.WattKw), 2) : Math.Round(wattPowerSeries.DefaultIfEmpty().Max(), 2);
        var relayOnPercentage = wattPoints.Count > 0
            ? Math.Round(wattPoints.Count(x => x.ActiveChannelCount > 0) / (double)wattPoints.Count * 100, 1)
            : 0;
        var totalWattEnergy = ComputeEnergyFromSeries(wattPoints.Select(x => x.created_at).ToArray(), wattPowerSeries);
        var averagePvKw = timeline.Count > 0 ? Math.Round(timeline.Average(x => x.PvKw), 2) : 0;
        var peakPvKw = timeline.Count > 0 ? Math.Round(timeline.Max(x => x.PvKw), 2) : 0;
        var peakConsumptionKw = timeline.Count > 0 ? Math.Round(timeline.Max(x => x.ConsumptionKw), 2) : 0;
        var baseLoadKw = ComputeBaseLoadKw(timeline);
        var peakImportKw = timeline.Count > 0 ? Math.Round(timeline.Where(x => x.GridKw < 0).Select(x => Math.Abs(x.GridKw)).DefaultIfEmpty().Max(), 2) : 0;
        var peakExportKw = timeline.Count > 0 ? Math.Round(timeline.Where(x => x.GridKw > 0).Select(x => x.GridKw).DefaultIfEmpty().Max(), 2) : 0;
        var pvSaturationPct = systemProfile.InstalledPvKw > 0 ? Math.Round(peakPvKw / systemProfile.InstalledPvKw * 100, 1) : 0;
        var currentPvSaturationPct = systemProfile.InstalledPvKw > 0 ? Math.Round(latestPvKw / systemProfile.InstalledPvKw * 100, 1) : 0;
        var currentWattUtilizationPct = systemProfile.WattMaxKw > 0 ? Math.Round(latestWattKw / systemProfile.WattMaxKw * 100, 1) : 0;
        var currentRelayAverageLoadPct = Math.Round(latestWatt?.AverageChannelLoadPercentage ?? initialLive?.relayAverageLoadPct ?? 0, 1);
        var batteryAutonomy = latestConsumptionKw > 0.05 && (latestBattery?.soc ?? 0) > 0
            ? Math.Round(((latestBattery?.soc ?? 0) / 100.0) * systemProfile.BatteryCapacityKwh / latestConsumptionKw, 1)
            : 0;
        var batteryThroughputToday = Math.Round(todayBatteryCharge + todayBatteryDischarge, 2);
        var batteryCycleToday = systemProfile.BatteryCapacityKwh > 0
            ? Math.Round(batteryThroughputToday / (systemProfile.BatteryCapacityKwh * 2d), 2)
            : 0;
        var lifetimeBatteryCharge = latestStats?.battery_charge_total ?? 0;
        var lifetimeBatteryDischarge = latestStats?.battery_discharge_total ?? 0;
        var batteryRoundtripProxyPct = lifetimeBatteryCharge > 0
            ? Math.Round(Math.Clamp(lifetimeBatteryDischarge / lifetimeBatteryCharge * 100, 0, 100), 1)
            : 0;
        var freshnessMinutes = initialLive != null
            ? Math.Max(0, Math.Round((DateTimeOffset.UtcNow - initialLive.time).TotalMinutes, 1))
            : 0;
        var lifetimePv = latestStats?.pv_generation_total ?? 0;
        var lifetimeConsumption = latestStats?.consumption_total ?? 0;
        var lifetimeImport = latestStats?.purchase_total ?? 0;
        var lifetimeExport = latestStats?.sell_total ?? 0;
        var lifetimeSelfUse = Math.Max(0, lifetimePv - lifetimeExport);
        var lifetimeSelfSufficiency = Math.Max(0, lifetimeConsumption - lifetimeImport);
        var projectedMonthlySelfSufficiency = ProjectMonthly(history.Select(x => x.SelfSufficiencyKwh), selfSufficiencyKwh);
        var projectedAnnualSelfSufficiency = Math.Round(projectedMonthlySelfSufficiency * 12, 1);
        var projectedMonthlyExport = ProjectMonthly(history.Select(x => x.Export), todayExport);
        var projectedAnnualExport = Math.Round(projectedMonthlyExport * 12, 1);

        var tariffBenchmarks = BuildTariffBenchmarks(selfSufficiencyKwh, projectedMonthlySelfSufficiency, projectedAnnualSelfSufficiency, lifetimeSelfSufficiency);
        var exportRevenue = BuildExportRevenue(todayExport, projectedMonthlyExport, projectedAnnualExport, lifetimeExport);
        var environmentalBenefits = BuildEnvironmentalBenefits(lifetimePv, tariffBenchmarks, exportRevenue);
        var energyScore = ComputeEnergyScore(selfConsumptionPct, selfSufficiencyPct, exportLossPct, freshnessMinutes, latestBattery?.soc ?? 0, currentPvSaturationPct, currentWattUtilizationPct);

        var statusPills = BuildStatusPills(initialLive, latestBattery, freshnessMinutes, selfSufficiencyPct, gridDependencyPct, currentPvSaturationPct, currentWattUtilizationPct);
        var deviceStates = BuildDeviceStates(latestPvKw, latestInverterKw, latestConsumptionKw, latestGridKw, latestBatteryKw, latestWattKw, latestBattery, currentPvSaturationPct, currentWattUtilizationPct, currentRelayAverageLoadPct, latestWatt);
        var relayStates = latestWatt?.ToRelayStates(relayCapacityKw) ?? initialLive?.relayStates ?? [];
        var topTariff = tariffBenchmarks.OrderByDescending(x => x.AnnualAvoidedCostEur).FirstOrDefault();
        var insights = BuildInsights(todayPv, todayConsumption, todayImport, todayExport, selfConsumptionPct, selfSufficiencyPct, latestBattery?.soc ?? 0, latestGridKw, latestWattKw, freshnessMinutes);
        var energyBreakdowns = BuildEnergyBreakdowns(todayPv, todayConsumption, todayExport, todayImport, todayBatteryCharge, todayBatteryDischarge, lifetimeSelfUse, lifetimeSelfSufficiency, lifetimeImport, lifetimeExport);

        return new DashboardData
        {
            Systems = systems,
            SelectedSnNumber = selectedSn,
            SystemName = string.IsNullOrWhiteSpace(selectedSystem.system_name) ? selectedSn : selectedSystem.system_name,
            SystemAddress = string.IsNullOrWhiteSpace(selectedSystem.system_address) ? "Lokalita nie je zadaná" : selectedSystem.system_address!,
            RangeStartUtc = fromUtc,
            RangeEndUtc = toUtc,
            RangeStartLocal = TimeZoneInfo.ConvertTime(fromUtc, _timeZone).DateTime,
            RangeEndLocal = TimeZoneInfo.ConvertTime(toUtc, _timeZone).DateTime,
            SelectedDay = day?.Date,
            HoursBack = normalizedHoursBack,
            SystemProfile = systemProfile,
            InstalledPvKw = systemProfile.InstalledPvKw,
            BatteryCapacityKwh = systemProfile.BatteryCapacityKwh,
            WattMaxKw = systemProfile.WattMaxKw,
            WattPoints = wattPoints,
            WattPowerKwSeries = wattPowerSeries,
            PvPoints = pvPoints,
            BatteryPoints = batteryPoints,
            GridPoints = gridPoints,
            History = history,
            LatestWatt = latestWatt,
            LatestGrid = latestGrid,
            LatestBattery = latestBattery,
            LatestStats = latestStats,
            InitialLive = initialLive,
            LatestPvKw = Math.Round(latestPvKw, 2),
            LatestConsumptionKw = Math.Round(latestConsumptionKw, 2),
            LatestGridKw = Math.Round(latestGridKw, 2),
            LatestBatteryKw = Math.Round(latestBatteryKw, 2),
            LatestInverterKw = Math.Round(latestInverterKw, 2),
            LatestWattKw = Math.Round(latestWattKw, 2),
            LatestBatterySoC = latestBattery?.soc ?? 0,
            LatestBatteryTempC = Math.Round(latestBattery?.temperature ?? 0, 1),
            CurrentPvSaturationPct = currentPvSaturationPct,
            CurrentWattUtilizationPct = currentWattUtilizationPct,
            CurrentRelayAverageLoadPct = currentRelayAverageLoadPct,
            TodayPv = Math.Round(todayPv, 1),
            TodayConsumption = Math.Round(todayConsumption, 1),
            TodayImport = Math.Round(todayImport, 1),
            TodayExport = Math.Round(todayExport, 1),
            TodayBatteryCharge = Math.Round(todayBatteryCharge, 1),
            TodayBatteryDischarge = Math.Round(todayBatteryDischarge, 1),
            TodaySelfUseKwh = Math.Round(todaySelfUse, 1),
            SelfConsumptionPct = selfConsumptionPct,
            SelfSufficiencyPct = selfSufficiencyPct,
            GridDependencyPct = gridDependencyPct,
            ExportLossPct = exportLossPct,
            FullLoadHoursToday = fullLoadHoursToday,
            SpecificYieldToday = fullLoadHoursToday,
            AvgWattKw = avgWattKw,
            MaxWattKw = maxWattKw,
            RelayOnPercentage = relayOnPercentage,
            TotalWattEnergyKwh = totalWattEnergy,
            AveragePvKw = averagePvKw,
            PeakPvKw = peakPvKw,
            PeakConsumptionKw = peakConsumptionKw,
            BaseLoadKw = baseLoadKw,
            PeakImportKw = peakImportKw,
            PeakExportKw = peakExportKw,
            PvSaturationPct = pvSaturationPct,
            BatteryAutonomyHours = batteryAutonomy,
            BatteryThroughputTodayKwh = batteryThroughputToday,
            BatteryCycleToday = batteryCycleToday,
            BatteryRoundtripProxyPct = batteryRoundtripProxyPct,
            EnergyScore = energyScore,
            DataFreshnessMinutes = freshnessMinutes,
            LifetimePv = Math.Round(lifetimePv, 1),
            LifetimeConsumption = Math.Round(lifetimeConsumption, 1),
            LifetimeImport = Math.Round(lifetimeImport, 1),
            LifetimeExport = Math.Round(lifetimeExport, 1),
            LifetimeBatteryCharge = Math.Round(lifetimeBatteryCharge, 1),
            LifetimeBatteryDischarge = Math.Round(lifetimeBatteryDischarge, 1),
            LifetimeSelfUseKwh = Math.Round(lifetimeSelfUse, 1),
            LifetimeSelfSufficiencyKwh = Math.Round(lifetimeSelfSufficiency, 1),
            ProjectedMonthlySelfSufficiencyKwh = projectedMonthlySelfSufficiency,
            ProjectedAnnualSelfSufficiencyKwh = projectedAnnualSelfSufficiency,
            ProjectedMonthlyExportKwh = projectedMonthlyExport,
            ProjectedAnnualExportKwh = projectedAnnualExport,
            RelayStates = relayStates,
            StatusPills = statusPills,
            DeviceStates = deviceStates,
            Insights = insights,
            TariffBenchmarks = tariffBenchmarks,
            EnergyBreakdowns = energyBreakdowns,
            ExportRevenue = exportRevenue,
            EnvironmentalBenefits = environmentalBenefits,
            Charts = charts
        };
    }

    public Task<LiveSnapshot?> GetLiveSnapshotAsync(string snNumber, CancellationToken cancellationToken = default)
    {
        var profile = ResolveSystemProfile(snNumber);
        return GetLiveSnapshotInternalAsync(snNumber, profile, ResolveRelayCapacityKw(profile), cancellationToken);
    }

    private async Task<LiveSnapshot?> GetLiveSnapshotInternalAsync(
        string snNumber,
        SystemProfile systemProfile,
        double relayCapacityKw,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(snNumber))
        {
            return null;
        }

        try
        {
            var wattTask = TryGetListAsync<WattRouterInfo>($"WATTROUTER_INFO?sn_number=eq.{snNumber}&order=created_at.desc&limit=1", cancellationToken);
            var gridTask = TryGetListAsync<GridInformation>($"GRID_INFORMATION?sn_number=eq.{snNumber}&order=created_at.desc&limit=1", cancellationToken);
            var batteryTask = TryGetListAsync<BatteryInformation>($"BATTERY_INFORMATION?sn_number=eq.{snNumber}&order=created_at.desc&limit=1", cancellationToken);
            var pvTask = TryGetListAsync<PvInformation>($"PV_INFORMATION?sn_number=eq.{snNumber}&order=created_at.desc&limit=16", cancellationToken);

            await Task.WhenAll(wattTask, gridTask, batteryTask, pvTask);

            var latestWatt = wattTask.Result.FirstOrDefault();
            var latestGrid = gridTask.Result.FirstOrDefault();
            var latestBattery = batteryTask.Result.FirstOrDefault();
            var pvList = pvTask.Result;

            if (latestWatt is null && latestGrid is null && latestBattery is null && pvList.Count == 0)
            {
                return null;
            }

            var latestPvGroup = pvList.Count == 0
                ? []
                : pvList.Where(x => x.created_at == pvList.Max(p => p.created_at)).ToArray();

            var pvLastPower = latestPvGroup.FirstOrDefault()?.power ?? 0;
            var pvTotal = latestPvGroup.Sum(x => x.power ?? 0);
            var gridPower = latestGrid?.active_power_pcc_total ?? 0;
            var inverterPower = latestGrid?.active_power_output_total ?? 0;
            var batteryPower = latestBattery?.power ?? 0;
            var consumption = ComputeConsumptionKw(gridPower, inverterPower, pvTotal, batteryPower);
            var wattPowerKw = latestWatt != null ? ComputeWattPowerKw(latestWatt, relayCapacityKw) : 0;

            return new LiveSnapshot
            {
                time = latestWatt?.created_at ?? latestGrid?.created_at ?? latestBattery?.created_at ?? DateTimeOffset.UtcNow,
                wattPowerPercentage = latestWatt?.powerPercentage,
                wattPowerKw = Math.Round(wattPowerKw, 2),
                relayCount = latestWatt?.ActiveChannelCount ?? 0,
                relayAverageLoadPct = Math.Round(latestWatt?.AverageChannelLoadPercentage ?? 0, 1),
                wattUtilizationPct = systemProfile.WattMaxKw > 0 ? Math.Round(wattPowerKw / systemProfile.WattMaxKw * 100, 1) : 0,
                gridPower = Math.Round(gridPower, 2),
                inverterPower = Math.Round(inverterPower, 2),
                pvPower = Math.Round(pvLastPower, 2),
                pvTotal = Math.Round(pvTotal, 2),
                pvSaturationPct = systemProfile.InstalledPvKw > 0 ? Math.Round(pvTotal / systemProfile.InstalledPvKw * 100, 1) : 0,
                batteryPower = Math.Round(batteryPower, 2),
                batteryTemperature = latestBattery?.temperature,
                consumption = Math.Round(consumption, 2),
                soc = latestBattery?.soc,
                gridFetch = latestWatt?.gridFetch,
                relayStates = latestWatt?.ToRelayStates(relayCapacityKw) ?? []
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch live snapshot for {SnNumber}", snNumber);
            return null;
        }
    }

    private async Task<List<T>> GetListAsync<T>(string relativeUrl, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(relativeUrl, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var data = await JsonSerializer.DeserializeAsync<List<T>>(
            stream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true },
            cancellationToken);

        return data ?? [];
    }

    private async Task<List<T>> TryGetListAsync<T>(string relativeUrl, CancellationToken cancellationToken)
    {
        try
        {
            return await GetListAsync<T>(relativeUrl, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Partial live query failed for {Url}", relativeUrl);
            return [];
        }
    }

    private (DateTimeOffset FromUtc, DateTimeOffset ToUtc) BuildWindow(DateTime? day, int hoursBack)
    {
        if (day.HasValue)
        {
            var localDayStart = DateTime.SpecifyKind(day.Value.Date, DateTimeKind.Unspecified);
            var localDayEnd = localDayStart.AddDays(1);
            var startUtc = TimeZoneInfo.ConvertTimeToUtc(localDayStart, _timeZone);
            var endUtc = TimeZoneInfo.ConvertTimeToUtc(localDayEnd, _timeZone);

            if (hoursBack is > 0 and < 24)
            {
                startUtc = endUtc.AddHours(-hoursBack);
            }

            return (new DateTimeOffset(startUtc), new DateTimeOffset(endUtc));
        }

        var toUtc = DateTimeOffset.UtcNow;
        var fromUtc = toUtc.AddHours(-hoursBack);
        return (fromUtc, toUtc);
    }

    private static int NormalizeHoursBack(int hoursBack)
    {
        return hoursBack switch
        {
            <= 0 => 24,
            > 168 => 168,
            _ => hoursBack
        };
    }

    private SystemProfile ResolveSystemProfile(string? snNumber)
    {
        if (!string.IsNullOrWhiteSpace(snNumber) &&
            _catalog.SystemProfiles.TryGetValue(snNumber, out var profile))
        {
            return profile;
        }

        return _catalog.DefaultSystemProfile ?? new SystemProfile();
    }

    private static double ResolveRelayCapacityKw(SystemProfile systemProfile)
    {
        if (systemProfile.WattMaxKw > 0)
        {
            return Math.Round(systemProfile.WattMaxKw / RelayChannelCount, 3);
        }

        return DefaultRelayCapacityKw;
    }

    private static double ComputeWattPowerKw(WattRouterInfo point, double relayCapacityKw)
    {
        var modulated = (point.powerPercentage ?? 0) / 100.0 * relayCapacityKw;
        var relays = point.RelaysOnCount * relayCapacityKw;
        return Math.Round(modulated + relays, 2);
    }

    private static double ComputeConsumptionKw(double gridKw, double inverterKw, double pvKw, double batteryKw)
    {
        if (Math.Abs(inverterKw) > 0.01)
        {
            return Math.Round(Math.Max(0, Math.Abs(inverterKw - gridKw)), 2);
        }

        return Math.Round(Math.Max(0, pvKw - gridKw - batteryKw), 2);
    }

    private static double SumLatestPvGroup(IReadOnlyList<PvInformation> pvPoints)
    {
        if (pvPoints.Count == 0)
        {
            return 0;
        }

        var latest = pvPoints.Max(x => x.created_at);
        return Math.Round(pvPoints.Where(x => x.created_at == latest).Sum(x => x.power ?? 0), 2);
    }

    private List<DailyHistoryPoint> BuildHistory(IReadOnlyList<StatisticalInformation> rawStats)
    {
        return rawStats
            .GroupBy(x => TimeZoneInfo.ConvertTime(x.timestamp, _timeZone).Date)
            .Select(group => group.OrderBy(x => x.timestamp).Last())
            .OrderBy(x => x.timestamp)
            .Select(item =>
            {
                var pv = item.pv_generation_today ?? 0;
                var consumption = item.consumption_today ?? 0;
                var import = item.purchase_today ?? 0;
                var export = item.sell_today ?? 0;
                var charge = item.battery_charge_today ?? 0;
                var discharge = item.battery_discharge_today ?? 0;
                var selfUse = Math.Max(0, pv - export);
                var selfSufficiency = Math.Max(0, consumption - import);
                var localDate = TimeZoneInfo.ConvertTime(item.timestamp, _timeZone).DateTime;

                return new DailyHistoryPoint(
                    localDate.ToString("yyyy-MM-dd"),
                    localDate.ToString("dd.MM."),
                    Math.Round(pv, 1),
                    Math.Round(consumption, 1),
                    Math.Round(import, 1),
                    Math.Round(export, 1),
                    Math.Round(charge, 1),
                    Math.Round(discharge, 1),
                    Math.Round(selfUse, 1),
                    pv > 0 ? Math.Round(selfUse / pv * 100, 1) : 0,
                    Math.Round(selfSufficiency, 1),
                    consumption > 0 ? Math.Round(selfSufficiency / consumption * 100, 1) : 0);
            })
            .ToList();
    }

    private StatisticalInformation? ResolveLatestStats(IReadOnlyList<StatisticalInformation> stats, DateTime? day)
    {
        if (stats.Count == 0)
        {
            return null;
        }

        if (!day.HasValue)
        {
            return stats.OrderBy(x => x.timestamp).LastOrDefault();
        }

        var requestedDay = day.Value.Date;
        var exactMatch = stats
            .Where(x => TimeZoneInfo.ConvertTime(x.timestamp, _timeZone).Date == requestedDay)
            .OrderBy(x => x.timestamp)
            .LastOrDefault();

        if (exactMatch != null)
        {
            return exactMatch;
        }

        return stats
            .Where(x => TimeZoneInfo.ConvertTime(x.timestamp, _timeZone).Date <= requestedDay)
            .OrderBy(x => x.timestamp)
            .LastOrDefault();
    }

    private static double ComputeEnergyFromSeries(IReadOnlyList<DateTimeOffset> timestamps, IReadOnlyList<double> powerKwSeries)
    {
        if (timestamps.Count < 2 || powerKwSeries.Count != timestamps.Count)
        {
            return 0;
        }

        var totalKwh = 0d;
        for (var i = 1; i < timestamps.Count; i++)
        {
            var durationHours = (timestamps[i] - timestamps[i - 1]).TotalHours;
            if (durationHours <= 0)
            {
                continue;
            }

            var avgPower = (powerKwSeries[i] + powerKwSeries[i - 1]) / 2d;
            totalKwh += avgPower * durationHours;
        }

        return Math.Round(totalKwh, 2);
    }

    private static double ComputeEnergyScore(
        double selfConsumptionPct,
        double selfSufficiencyPct,
        double exportLossPct,
        double freshnessMinutes,
        int batterySoc,
        double pvSaturationPct,
        double wattUtilizationPct)
    {
        var score =
            (selfConsumptionPct * 0.24) +
            (selfSufficiencyPct * 0.24) +
            ((100 - exportLossPct) * 0.12) +
            (Math.Clamp(batterySoc, 0, 100) * 0.14) +
            (Math.Max(0, 100 - freshnessMinutes * 3) * 0.1) +
            (Math.Clamp(pvSaturationPct, 0, 100) * 0.08) +
            (Math.Min(100, wattUtilizationPct) * 0.08);

        return Math.Round(Math.Clamp(score, 0, 100), 0);
    }

    private static double ComputeBaseLoadKw(IReadOnlyList<TimeSeriesPoint> timeline)
    {
        var values = timeline
            .Select(x => x.ConsumptionKw)
            .Where(x => x > 0.05)
            .OrderBy(x => x)
            .ToArray();

        if (values.Length == 0)
        {
            return 0;
        }

        var take = Math.Max(1, values.Length / 8);
        return Math.Round(values.Take(take).Average(), 2);
    }

    private static double ProjectMonthly(IEnumerable<double> source, double fallbackTodayValue)
    {
        var recent = source.TakeLast(30).ToArray();
        if (recent.Length == 0)
        {
            return Math.Round(fallbackTodayValue * 30, 1);
        }

        return Math.Round(recent.Average() * 30, 1);
    }

    private IReadOnlyList<TariffBenchmarkResult> BuildTariffBenchmarks(
        double dailySelfSufficiencyKwh,
        double monthlySelfSufficiencyKwh,
        double annualSelfSufficiencyKwh,
        double lifetimeSelfSufficiencyKwh)
    {
        return _catalog.TariffBenchmarks
            .Select(item => new TariffBenchmarkResult(
                item.ProviderName,
                item.EffectiveDate,
                item.Notes,
                item.SourceLabel,
                item.SourceUrl,
                item.ImportRateEurPerKwh,
                item.IncludesDistribution,
                item.IncludesVat,
                Math.Round(dailySelfSufficiencyKwh * item.ImportRateEurPerKwh, 2),
                Math.Round(monthlySelfSufficiencyKwh * item.ImportRateEurPerKwh, 2),
                Math.Round(annualSelfSufficiencyKwh * item.ImportRateEurPerKwh, 2),
                Math.Round(lifetimeSelfSufficiencyKwh * item.ImportRateEurPerKwh, 2)))
            .ToArray();
    }

    private ExportRevenueSummary BuildExportRevenue(
        double todayExportKwh,
        double monthlyExportKwh,
        double annualExportKwh,
        double lifetimeExportKwh)
    {
        var benchmark = _catalog.ExportBenchmark ?? new ExportBenchmark();

        return new ExportRevenueSummary
        {
            Label = benchmark.Label,
            EffectiveDate = benchmark.EffectiveDate,
            Notes = benchmark.Notes,
            SourceLabel = benchmark.SourceLabel,
            SourceUrl = benchmark.SourceUrl,
            RateEurPerKwh = benchmark.RateEurPerKwh,
            DailyRevenueEur = Math.Round(todayExportKwh * benchmark.RateEurPerKwh, 2),
            MonthlyRevenueEur = Math.Round(monthlyExportKwh * benchmark.RateEurPerKwh, 2),
            AnnualRevenueEur = Math.Round(annualExportKwh * benchmark.RateEurPerKwh, 2),
            LifetimeRevenueEur = Math.Round(lifetimeExportKwh * benchmark.RateEurPerKwh, 2)
        };
    }

    private EnvironmentalBenefitSummary BuildEnvironmentalBenefits(
        double lifetimePvKwh,
        IReadOnlyList<TariffBenchmarkResult> tariffBenchmarks,
        ExportRevenueSummary exportRevenue)
    {
        var factors = _catalog.EnvironmentalFactors ?? new EnvironmentalFactors();
        var bestAnnualAvoided = tariffBenchmarks.Count > 0 ? tariffBenchmarks.Max(x => x.AnnualAvoidedCostEur) : 0;
        var bestLifetimeAvoided = tariffBenchmarks.Count > 0 ? tariffBenchmarks.Max(x => x.LifetimeAvoidedCostEur) : 0;
        var co2Kg = lifetimePvKwh * factors.Co2KgPerKwh;

        return new EnvironmentalBenefitSummary
        {
            Co2SavedTons = Math.Round(co2Kg / 1000d, 2),
            CoalSavedTons = Math.Round(lifetimePvKwh * factors.CoalKgPerKwh / 1000d, 2),
            TreesEquivalent = factors.TreeKgCo2PerYear > 0 ? Math.Round(co2Kg / factors.TreeKgCo2PerYear, 0) : 0,
            AnnualYieldEur = Math.Round(bestAnnualAvoided + exportRevenue.AnnualRevenueEur, 2),
            LifetimeYieldEur = Math.Round(bestLifetimeAvoided + exportRevenue.LifetimeRevenueEur, 2)
        };
    }

    private IReadOnlyList<StatusPill> BuildStatusPills(
        LiveSnapshot? live,
        BatteryInformation? battery,
        double freshnessMinutes,
        double selfSufficiencyPct,
        double gridDependencyPct,
        double pvSaturationPct,
        double wattUtilizationPct)
    {
        var gridPowerOverride = live?.gridPower ?? 0;
        var gridStateOverride = gridPowerOverride switch
        {
            > 0.15 => new StatusPill("Siet", "Export", "good"),
            < -0.15 => new StatusPill("Siet", "Import", "warning"),
            _ => new StatusPill("Siet", "Rovnovaha", "neutral")
        };

        var batteryStateOverride = (battery?.power ?? 0) switch
        {
            > 0.15f => new StatusPill("Bateria", "Nabijanie", "good"),
            < -0.15f => new StatusPill("Bateria", "Vybijanie", "accent"),
            _ => new StatusPill("Bateria", "Stabilna", "neutral")
        };

        var freshnessStateOverride = freshnessMinutes switch
        {
            <= 5 => new StatusPill("Telemetria", "Live", "good"),
            <= 20 => new StatusPill("Telemetria", "Mierne oneskorenie", "warning"),
            _ => new StatusPill("Telemetria", "Skontroluj sync", "danger")
        };

        var autonomyStateOverride = selfSufficiencyPct switch
        {
            >= 80 => new StatusPill("Sebestacnost", "Silna", "good"),
            >= 55 => new StatusPill("Sebestacnost", "Vyrovnana", "accent"),
            _ => new StatusPill("Sebestacnost", $"Siet {gridDependencyPct:0.#} %", "warning")
        };

        var pvStateOverride = pvSaturationPct switch
        {
            >= 90 => new StatusPill("PV limit", $"{pvSaturationPct:0.#} %", "good"),
            >= 55 => new StatusPill("PV limit", $"{pvSaturationPct:0.#} %", "accent"),
            _ => new StatusPill("PV limit", $"{pvSaturationPct:0.#} %", "neutral")
        };

        var wattStateOverride = wattUtilizationPct switch
        {
            >= 60 => new StatusPill("WattRouter", $"{wattUtilizationPct:0.#} %", "good"),
            > 5 => new StatusPill("WattRouter", $"{wattUtilizationPct:0.#} %", "accent"),
            _ => new StatusPill("WattRouter", "Idle", "neutral")
        };

        return [gridStateOverride, batteryStateOverride, freshnessStateOverride, autonomyStateOverride, pvStateOverride, wattStateOverride];

        var gridPower = live?.gridPower ?? 0;
        var gridState = gridPower switch
        {
            > 0.15 => new StatusPill("Sieť", "Export", "good"),
            < -0.15 => new StatusPill("Sieť", "Import", "warning"),
            _ => new StatusPill("Sieť", "Rovnováha", "neutral")
        };

        var batteryState = (battery?.power ?? 0) switch
        {
            > 0.15f => new StatusPill("Batéria", "Nabíja sa", "good"),
            < -0.15f => new StatusPill("Batéria", "Dodáva energiu", "accent"),
            _ => new StatusPill("Batéria", "Stabilná", "neutral")
        };

        var freshnessState = freshnessMinutes switch
        {
            <= 5 => new StatusPill("Telemetria", "Live", "good"),
            <= 20 => new StatusPill("Telemetria", "Mierne oneskorená", "warning"),
            _ => new StatusPill("Telemetria", "Skontroluj sync", "danger")
        };

        var autonomyState = selfSufficiencyPct switch
        {
            >= 80 => new StatusPill("Sebestačnosť", "Silná", "good"),
            >= 55 => new StatusPill("Sebestačnosť", "Vyrovnaná", "accent"),
            _ => new StatusPill("Sebestačnosť", $"Závislosť {gridDependencyPct:0.#} %", "warning")
        };

        var pvState = pvSaturationPct switch
        {
            >= 90 => new StatusPill("PV limit", $"{pvSaturationPct:0.#} %", "good"),
            >= 55 => new StatusPill("PV limit", $"{pvSaturationPct:0.#} %", "accent"),
            _ => new StatusPill("PV limit", $"{pvSaturationPct:0.#} %", "neutral")
        };

        var wattState = wattUtilizationPct switch
        {
            >= 60 => new StatusPill("WattRouter", $"{wattUtilizationPct:0.#} %", "good"),
            > 5 => new StatusPill("WattRouter", $"{wattUtilizationPct:0.#} %", "accent"),
            _ => new StatusPill("WattRouter", "Idle", "neutral")
        };

        return [gridState, batteryState, freshnessState, autonomyState, pvState, wattState];
    }

    private IReadOnlyList<DeviceState> BuildDeviceStates(
        double pvKw,
        double inverterKw,
        double consumptionKw,
        double gridKw,
        double batteryKw,
        double wattKw,
        BatteryInformation? battery,
        double pvSaturationPct,
        double wattUtilizationPct,
        double relayAverageLoadPct,
        WattRouterInfo? watt)
    {
        return
        [
            new DeviceState("PV pole", $"{pvKw:0.00} kW", $"Saturacia {pvSaturationPct:0.#} % z instalovaneho vykonu", pvKw > 0.1 ? "good" : "neutral"),
            new DeviceState("Menic", $"{inverterKw:0.00} kW", "Hlavny AC uzol systemu", Math.Abs(inverterKw) > 0.1 ? "accent" : "neutral"),
            new DeviceState("Domacnost", $"{consumptionKw:0.00} kW", "Aktualny odber objektu", consumptionKw > 0.1 ? "accent" : "neutral"),
            new DeviceState("Siet", $"{gridKw:0.00} kW", gridKw > 0 ? "Prebytky smeruju do siete" : gridKw < 0 ? "Dom je v importe" : "Takmer nulovy tok", gridKw > 0 ? "good" : gridKw < 0 ? "warning" : "neutral"),
            new DeviceState("Bateria", $"{batteryKw:0.00} kW", $"SOC {(battery?.soc ?? 0):0} %, SOH {(battery?.soh ?? 0):0} %", batteryKw > 0 ? "good" : batteryKw < 0 ? "accent" : "neutral"),
            new DeviceState("WattRouter", $"{wattKw:0.00} kW", $"Vytazenie {wattUtilizationPct:0.#} %, priemer SSR {relayAverageLoadPct:0.#} %", wattKw > 0.1 ? "good" : "neutral")
        ];

        return
        [
            new DeviceState("PV pole", $"{pvKw:0.00} kW", $"Špička {pvKw * 1000:0} W", pvKw > 0.1 ? "good" : "neutral"),
            new DeviceState("Domácnosť", $"{consumptionKw:0.00} kW", "Aktuálny odber objektu", consumptionKw > 0.1 ? "accent" : "neutral"),
            new DeviceState("Sieť", $"{gridKw:0.00} kW", gridKw > 0 ? "Prebytky smerujú do siete" : gridKw < 0 ? "Čerpáš zo siete" : "Takmer nulový tok", gridKw > 0 ? "good" : gridKw < 0 ? "warning" : "neutral"),
            new DeviceState("Batéria", $"{batteryKw:0.00} kW", $"SOC {(battery?.soc ?? 0):0} %, SOH {(battery?.soh ?? 0):0} %", batteryKw > 0 ? "good" : batteryKw < 0 ? "accent" : "neutral"),
            new DeviceState("WattRouter", $"{wattKw:0.00} kW", $"{watt?.RelaysOnCount ?? 0} relé aktívnych", wattKw > 0.1 ? "good" : "neutral")
        ];
    }

    private IReadOnlyList<InsightItem> BuildInsights(
        double todayPv,
        double todayConsumption,
        double todayImport,
        double todayExport,
        double selfConsumptionPct,
        double selfSufficiencyPct,
        int batterySoc,
        double latestGridKw,
        double latestWattKw,
        double freshnessMinutes)
    {
        var insightsOverride = new List<InsightItem>();

        if (todayExport > 1.5 && selfConsumptionPct < 75)
        {
            insightsOverride.Add(new InsightItem(
                "Presun viac zataze do slnecneho okna",
                $"Do siete dnes odislo {todayExport:0.0} kWh. TUV, nabijanie alebo flexibilne spotrebice sa oplati presunut do casu prebytkov.",
                "warning"));
        }

        if (todayImport > 2 && selfSufficiencyPct < 60)
        {
            insightsOverride.Add(new InsightItem(
                "Nocny import je stale citelny",
                $"Import zo siete je {todayImport:0.0} kWh pri spotrebe {todayConsumption:0.0} kWh. Sleduj standby odbery a rezervu baterie na vecer.",
                "accent"));
        }

        if (batterySoc < 20 && latestGridKw < -0.2)
        {
            insightsOverride.Add(new InsightItem(
                "Bateria je nizko",
                $"SOC baterie je len {batterySoc:0} %. Pri dalsej importnej spicke zvaz ochranny limit alebo presun zataze mimo vecernu spicku.",
                "danger"));
        }

        if (latestWattKw > 0.3)
        {
            insightsOverride.Add(new InsightItem(
                "WattRouter odklana prebytky",
                $"Do ohrevu ide priblizne {latestWattKw:0.00} kW. To pomaha tlmit export a zvysuje vlastnu spotrebu.",
                "good"));
        }

        if (todayPv > 0 && selfConsumptionPct >= 85 && selfSufficiencyPct >= 70)
        {
            insightsOverride.Add(new InsightItem(
                "Dnesny rezim je velmi efektivny",
                $"Vlastna spotreba {selfConsumptionPct:0.#} % a sebestacnost {selfSufficiencyPct:0.#} % su nad standardom.",
                "good"));
        }

        if (freshnessMinutes > 20)
        {
            insightsOverride.Add(new InsightItem(
                "Live telemetria meska",
                $"Posledny snapshot je stary asi {freshnessMinutes:0.#} min. Skontroluj logger, komunikaciu menica alebo ingest do Supabase.",
                "danger"));
        }

        if (insightsOverride.Count == 0)
        {
            insightsOverride.Add(new InsightItem(
                "System ide stabilne",
                "Nevidim vyrazny problem. Sleduj trend importu, vyuzitie WattRoutera a dlhodobe zatazenie baterie.",
                "neutral"));
        }

        return insightsOverride;

        var insights = new List<InsightItem>();

        if (todayExport > 1.5 && selfConsumptionPct < 75)
        {
            insights.Add(new InsightItem(
                "Presuň viac záťaže do prebytkov",
                $"Do siete dnes odišlo {todayExport:0.0} kWh. Oplatí sa posunúť TUV, nabíjanie alebo ďalšie spotrebiče do času špičky FV.",
                "warning"));
        }

        if (todayImport > 2 && selfSufficiencyPct < 60)
        {
            insights.Add(new InsightItem(
                "Nočná spotreba ťa tlačí do importu",
                $"Import zo siete je {todayImport:0.0} kWh pri spotrebe {todayConsumption:0.0} kWh. Skús znížiť standby odbery alebo upraviť rezervu batérie.",
                "accent"));
        }

        if (batterySoc < 20 && latestGridKw < -0.2)
        {
            insights.Add(new InsightItem(
                "Batéria je nízko",
                $"SOC batérie je len {batterySoc:0} %. Pri ďalšom importe zváž ochranný limit alebo posun spotreby mimo večernú špičku.",
                "danger"));
        }

        if (latestWattKw > 0.3)
        {
            insights.Add(new InsightItem(
                "WattRouter práve využíva prebytky",
                $"Do ohrevu ide približne {latestWattKw:0.00} kW. To pomáha udržať export pod kontrolou a zvyšuje vlastnú spotrebu.",
                "good"));
        }

        if (todayPv > 0 && selfConsumptionPct >= 85 && selfSufficiencyPct >= 70)
        {
            insights.Add(new InsightItem(
                "Prevádzka je dnes veľmi efektívna",
                $"Vlastná spotreba {selfConsumptionPct:0.#} % a sebestačnosť {selfSufficiencyPct:0.#} % sú nad štandardom. Toto je cieľový režim systému.",
                "good"));
        }

        if (freshnessMinutes > 20)
        {
            insights.Add(new InsightItem(
                "Dáta nie sú úplne čerstvé",
                $"Posledná telemetria mešká asi {freshnessMinutes:0.#} min. Skontroluj pripojenie meniča, logger alebo Supabase ingest.",
                "danger"));
        }

        if (insights.Count == 0)
        {
            insights.Add(new InsightItem(
                "Systém ide stabilne",
                "Nevidím výrazný problém. Sleduj len trend importu zo siete a udržuj batériu v zdravom pracovnom pásme.",
                "neutral"));
        }

        return insights;
    }

    private static IReadOnlyList<EnergyBreakdownBar> BuildEnergyBreakdowns(
        double todayPv,
        double todayConsumption,
        double todayExport,
        double todayImport,
        double todayBatteryCharge,
        double todayBatteryDischarge,
        double lifetimeSelfUse,
        double lifetimeSelfSufficiency,
        double lifetimeImport,
        double lifetimeExport)
    {
        var directSolarUse = Math.Max(0, todayPv - todayExport - todayBatteryCharge);
        var solarToLoad = Math.Max(0, todayConsumption - todayImport - todayBatteryDischarge);

        return
        [
            new EnergyBreakdownBar
            {
                Title = "Dnesna vyroba",
                TotalKwh = Math.Round(todayPv, 1),
                Segments = NormalizeSegments(
                    todayPv,
                    [
                        new EnergyBarSegment("Priamo spotrebovane", Math.Round(directSolarUse, 1), "solar"),
                        new EnergyBarSegment("Nabijanie baterie", Math.Round(todayBatteryCharge, 1), "battery"),
                        new EnergyBarSegment("Export do siete", Math.Round(todayExport, 1), "grid")
                    ])
            },
            new EnergyBreakdownBar
            {
                Title = "Dnesna spotreba",
                TotalKwh = Math.Round(todayConsumption, 1),
                Segments = NormalizeSegments(
                    todayConsumption,
                    [
                        new EnergyBarSegment("Pokryte z FV", Math.Round(solarToLoad, 1), "solar"),
                        new EnergyBarSegment("Vybitie baterie", Math.Round(todayBatteryDischarge, 1), "battery"),
                        new EnergyBarSegment("Nakup zo siete", Math.Round(todayImport, 1), "import")
                    ])
            },
            new EnergyBreakdownBar
            {
                Title = "Celozivotny stav",
                TotalKwh = Math.Round(lifetimeSelfUse + lifetimeImport + lifetimeExport, 1),
                Segments = NormalizeSegments(
                    lifetimeSelfUse + lifetimeImport + lifetimeExport,
                    [
                        new EnergyBarSegment("Lokalne pokrytie", Math.Round(lifetimeSelfSufficiency, 1), "good"),
                        new EnergyBarSegment("Import", Math.Round(lifetimeImport, 1), "import"),
                        new EnergyBarSegment("Export", Math.Round(lifetimeExport, 1), "grid")
                    ])
            }
        ];
    }

    private static IReadOnlyList<EnergyBarSegment> NormalizeSegments(double totalKwh, IReadOnlyList<EnergyBarSegment> segments)
    {
        if (totalKwh <= 0 || segments.Count == 0)
        {
            return segments;
        }

        var currentTotal = segments.Sum(x => Math.Max(0, x.ValueKwh));
        if (Math.Abs(currentTotal - totalKwh) <= 0.15)
        {
            return segments;
        }

        var normalized = new List<EnergyBarSegment>(segments.Count);
        var correction = Math.Max(0, Math.Round(totalKwh - currentTotal, 1));

        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            normalized.Add(i == 0
                ? segment with { ValueKwh = Math.Round(segment.ValueKwh + correction, 1) }
                : segment with { ValueKwh = Math.Round(Math.Max(0, segment.ValueKwh), 1) });
        }

        return normalized;
    }

    private DashboardChartPayload BuildCharts(
        IReadOnlyList<WattRouterInfo> wattPoints,
        IReadOnlyList<double> wattPowerSeries,
        IReadOnlyList<PvInformation> pvPoints,
        IReadOnlyList<BatteryInformation> batteryPoints,
        IReadOnlyList<GridInformation> gridPoints,
        IReadOnlyList<DailyHistoryPoint> history,
        SystemProfile systemProfile)
    {
        var pvMap = pvPoints
            .GroupBy(x => x.created_at)
            .ToDictionary(
                group => group.Key,
                group =>
                {
                    var ordered = group.OrderBy(x => x.mppt).ToArray();
                    var mppt1 = ordered.ElementAtOrDefault(0)?.power ?? 0;
                    var mppt2 = ordered.ElementAtOrDefault(1)?.power ?? 0;
                    var total = ordered.Sum(x => x.power ?? 0);
                    return (Total: (double)total, Mppt1: (double)mppt1, Mppt2: (double)mppt2);
                });

        var gridMap = gridPoints.ToDictionary(x => x.created_at, x => x);
        var batteryMap = batteryPoints.ToDictionary(x => x.created_at, x => x);

        var timestamps = new HashSet<DateTimeOffset>(wattPoints.Select(x => x.created_at));
        foreach (var timestamp in pvPoints.Select(x => x.created_at))
        {
            timestamps.Add(timestamp);
        }

        foreach (var timestamp in gridPoints.Select(x => x.created_at))
        {
            timestamps.Add(timestamp);
        }

        foreach (var timestamp in batteryPoints.Select(x => x.created_at))
        {
            timestamps.Add(timestamp);
        }

        var orderedTimes = timestamps.OrderBy(x => x).ToArray();
        var wattLookup = wattPoints
            .Select((point, index) => new { point.created_at, Power = wattPowerSeries.ElementAtOrDefault(index), Point = point })
            .ToDictionary(x => x.created_at, x => x);

        var timeline = orderedTimes.Select(time =>
        {
            var local = TimeZoneInfo.ConvertTime(time, _timeZone);
            var grid = gridMap.GetValueOrDefault(time);
            var battery = batteryMap.GetValueOrDefault(time);
            var pv = pvMap.GetValueOrDefault(time);
            var watt = wattLookup.GetValueOrDefault(time);

            var gridKw = grid?.active_power_pcc_total ?? 0;
            var inverterKw = grid?.active_power_output_total ?? 0;
            var batteryKw = battery?.power ?? 0;
            var pvKw = pv.Total;
            var consumptionKw = ComputeConsumptionKw(gridKw, inverterKw, pvKw, batteryKw);
            var pvSaturationPct = systemProfile.InstalledPvKw > 0 ? Math.Round(pvKw / systemProfile.InstalledPvKw * 100, 1) : 0;
            var wattUtilizationPct = systemProfile.WattMaxKw > 0 ? Math.Round((watt?.Power ?? 0) / systemProfile.WattMaxKw * 100, 1) : 0;

            return new TimeSeriesPoint(
                time.ToUnixTimeMilliseconds(),
                local.ToString("HH:mm"),
                Math.Round(pvKw, 2),
                Math.Round(consumptionKw, 2),
                Math.Round(gridKw, 2),
                Math.Round(batteryKw, 2),
                Math.Round(inverterKw, 2),
                Math.Round(watt?.Power ?? 0, 2),
                Math.Round((double)(battery?.soc ?? 0), 1),
                pvSaturationPct,
                wattUtilizationPct,
                Math.Round(watt?.Point.AverageChannelLoadPercentage ?? 0, 1),
                watt?.Point.ActiveChannelCount ?? 0,
                Math.Round(pv.Mppt1, 2),
                Math.Round(pv.Mppt2, 2),
                watt?.Point.gridFetch ?? false);
        }).ToList();

        return new DashboardChartPayload
        {
            Timeline = timeline,
            History = history
        };
    }
}
