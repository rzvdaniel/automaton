
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Automaton.Api.Models;
using Automaton.Api.Data;
using Automaton.Api.Entities;

namespace Automaton.Api.Services;

/// <summary>
/// Service to manage application settings stored in database
/// </summary>
public class SettingsService
{
    private const string StoreSettingsKey = "Store.Settings";

    private readonly ApplicationDbContext _dbContext;
    private readonly Serilog.ILogger _logger;

    public SettingsService(ApplicationDbContext dbContext)
    {
        _dbContext = dbContext;
        _logger = Serilog.Log.ForContext<SettingsService>();
    }

    public async Task<StoreSettings> GetStoreSettingsAsync()
    {
        var settings = await GetSettingAsync<StoreSettings>(StoreSettingsKey);
        // Missing or unknown values keep the documented default: a public store.
        return settings?.Mode == StoreSettings.Disabled
            ? new StoreSettings { Mode = StoreSettings.Disabled }
            : new StoreSettings();
    }

    public Task SaveStoreSettingsAsync(StoreSettings settings)
    {
        var mode = settings.Mode?.Trim().ToLowerInvariant();
        if (mode is not (StoreSettings.Public or StoreSettings.Disabled))
        {
            throw new ArgumentException($"Store mode must be '{StoreSettings.Public}' or '{StoreSettings.Disabled}'.");
        }

        return SaveSettingAsync(
            StoreSettingsKey,
            new StoreSettings { Mode = mode },
            "Public app store visibility for this installation.");
    }

    private async Task<T?> GetSettingAsync<T>(string key)
    {
        try
        {
            var setting = await _dbContext.Settings.FirstOrDefaultAsync(s => s.Key == key);
            if (setting == null || string.IsNullOrWhiteSpace(setting.Value))
            {
                return default;
            }

            return JsonSerializer.Deserialize<T>(
                setting.Value,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException ex)
        {
            _logger.Error(ex, "Failed to deserialize setting {SettingKey}", key);
            return default;
        }
    }

    private async Task SaveSettingAsync<T>(string key, T value, string description)
    {
        var json = JsonSerializer.Serialize(value);
        var setting = await _dbContext.Settings.FirstOrDefaultAsync(s => s.Key == key);

        if (setting == null)
        {
            setting = new Setting
            {
                Key = key,
                Value = json,
                Description = description,
                UpdatedAt = DateTime.UtcNow
            };
            _dbContext.Settings.Add(setting);
        }
        else
        {
            setting.Value = json;
            setting.Description = description;
            setting.UpdatedAt = DateTime.UtcNow;
            _dbContext.Entry(setting).State = EntityState.Modified;
        }

        await _dbContext.SaveChangesAsync();
    }
}
