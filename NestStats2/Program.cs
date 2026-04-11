using NestStats2.Models;
using NestStats2.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorPages();
builder.Services
    .AddOptions<SupabaseOptions>()
    .Bind(builder.Configuration.GetSection(SupabaseOptions.SectionName));
builder.Services
    .AddOptions<DashboardCatalogOptions>()
    .Bind(builder.Configuration.GetSection(DashboardCatalogOptions.SectionName));
builder.Services.AddHttpClient<IEnergyDashboardService, SupabaseEnergyDashboardService>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseAuthorization();
app.MapRazorPages();
app.Run();
