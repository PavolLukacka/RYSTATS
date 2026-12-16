# RYSTATS – energetický dashboard

Webová aplikácia v **ASP.NET Core (Razor Pages, .NET 10)**, ktorá zobrazuje dáta fotovoltických systémov uložené
v **Supabase**: živé výkony, prehľad systémov a porovnanie cien elektriny rôznych dodávateľov.

## Spustenie

```powershell
cd NestStats2
.\run-net10.ps1        # alebo: dotnet run
```

Pripojenie k Supabase sa nastavuje v `NestStats2/appsettings.json` (`Supabase:Url`, `Supabase:AnonKey`).
Profil systému (výkon FV, kapacita batérie) a tarify na porovnanie sú v sekcii `DashboardCatalog`.

## Štruktúra

| Cesta | Obsah |
|---|---|
| `NestStats2/Services/SupabaseEnergyDashboardService.cs` | čítanie dát zo Supabase |
| `NestStats2/Models/` | modely dashboardu a nastavení |
| `NestStats2/Pages/` | Razor stránky |

Súvisiaci projekt: [NestStats](https://github.com/PavolLukacka/NestStats).
