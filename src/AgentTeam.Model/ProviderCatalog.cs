using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentTeam.Model;

/// <summary>
/// provider 档位目录：内存注册表 + 用户级 JSON 持久化（默认 %LOCALAPPDATA%\AgentTeam\providers.json）。
/// 只保存协议、端点、模型、凭据引用与能力声明；密钥由凭据管理器持有，配置与导出文件都不含密钥。
/// 写入采用临时文件替换，避免进程中断留下半截配置。
/// </summary>
public sealed class ProviderCatalog : IProviderRegistry
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private readonly Lock _gate = new();
    private readonly string _filePath;
    private readonly Dictionary<string, ProviderProfile> _profiles = new(StringComparer.Ordinal);
    private string _activeProviderId = string.Empty;

    /// <summary>
    /// 装载目录。文件存在且至少有一条合法档位时以文件为准；否则使用 <paramref name="defaults"/> 作为初始档位。
    /// 文件损坏时退回默认档位，不覆盖原文件，直到用户下一次保存。
    /// </summary>
    public ProviderCatalog(string filePath, IReadOnlyList<ProviderProfile>? defaults = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = Path.GetFullPath(filePath);

        var file = ReadFile(_filePath);
        var loaded = file?.ToProfiles().ToArray();
        var seed = loaded is not { Length: > 0 };
        var profiles = seed
            ? (defaults ?? []).Where(profile => !string.IsNullOrWhiteSpace(profile.Id)).ToArray()
            : loaded!;

        foreach (var profile in profiles)
        {
            _profiles[profile.Id] = profile;
        }

        // 文件里有有效的当前档位就用它；否则用默认列表里的第一个，保持“首档即当前”的直觉。
        _activeProviderId = file?.ActiveProviderId is { Length: > 0 } active && _profiles.ContainsKey(active)
            ? active
            : profiles.FirstOrDefault()?.Id ?? FirstProfileId();

        // 首次启动（文件不存在）把默认档位落盘，用户一打开设置就能看到并导出；
        // 文件损坏时不覆盖，避免误删用户配置，等用户下一次保存再修正。
        if (seed && _profiles.Count > 0 && !File.Exists(_filePath))
        {
            try
            {
                WriteFile(_filePath, ProviderConfigFile.From(_activeProviderId, _profiles.Values));
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>配置文件绝对路径；界面只展示，不直接读写。</summary>
    public string FilePath => _filePath;

    /// <summary>当前档位 Id；目录为空时为 null。</summary>
    public string? ActiveProviderId
    {
        get
        {
            lock (_gate)
            {
                return _activeProviderId.Length == 0 ? null : _activeProviderId;
            }
        }
    }

    /// <summary>当前档位；目录为空时为 null。运行入口每次调用都重新读取，保证切档只影响下一次调用。</summary>
    public ProviderProfile? Active
    {
        get
        {
            lock (_gate)
            {
                return _activeProviderId.Length == 0
                    ? null
                    : _profiles.GetValueOrDefault(_activeProviderId);
            }
        }
    }

    public ProviderProfile? Get(string providerId)
    {
        lock (_gate)
        {
            return _profiles.GetValueOrDefault(providerId);
        }
    }

    public IReadOnlyList<ProviderProfile> List()
    {
        lock (_gate)
        {
            return _profiles.Values
                .OrderBy(profile => profile.Id, StringComparer.Ordinal)
                .ToArray();
        }
    }

    /// <summary>新增或覆盖档位；目录为空时同时把该档位设为当前。</summary>
    public void Upsert(ProviderProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentException.ThrowIfNullOrWhiteSpace(profile.Id, nameof(profile));

        lock (_gate)
        {
            _profiles[profile.Id] = profile;
            if (_activeProviderId.Length == 0)
            {
                _activeProviderId = profile.Id;
            }

            SaveUnlocked();
        }
    }

    /// <summary>删除档位；拒绝删除最后一个档位。删除当前档位时自动切到按 Id 排序的第一个。</summary>
    public bool Remove(string providerId)
    {
        lock (_gate)
        {
            if (_profiles.Count <= 1 || !_profiles.Remove(providerId))
            {
                return false;
            }

            if (string.Equals(_activeProviderId, providerId, StringComparison.Ordinal))
            {
                _activeProviderId = FirstProfileId();
            }

            SaveUnlocked();
            return true;
        }
    }

    /// <summary>设为当前档位；档位不存在时返回 false，不写文件。</summary>
    public bool SetActive(string providerId)
    {
        lock (_gate)
        {
            if (!_profiles.ContainsKey(providerId))
            {
                return false;
            }

            if (string.Equals(_activeProviderId, providerId, StringComparison.Ordinal))
            {
                return true;
            }

            _activeProviderId = providerId;
            SaveUnlocked();
            return true;
        }
    }

    /// <summary>导出非敏感配置 JSON；不含密钥，凭据只以引用名出现。</summary>
    public string ExportJson()
    {
        lock (_gate)
        {
            return JsonSerializer.Serialize(ProviderConfigFile.From(_activeProviderId, _profiles.Values), JsonOptions);
        }
    }

    /// <summary>把非敏感配置写到指定文件；未指定时写到配置文件同目录的 providers-export.json，返回绝对路径。</summary>
    public string ExportToFile(string? filePath = null)
    {
        lock (_gate)
        {
            var target = filePath is null
                ? Path.Combine(Path.GetDirectoryName(_filePath) ?? ".", "providers-export.json")
                : Path.GetFullPath(filePath);

            WriteFile(target, ProviderConfigFile.From(_activeProviderId, _profiles.Values));
            return target;
        }
    }

    private string FirstProfileId()
        => _profiles.Keys.OrderBy(id => id, StringComparer.Ordinal).FirstOrDefault() ?? string.Empty;

    private void SaveUnlocked()
        => WriteFile(_filePath, ProviderConfigFile.From(_activeProviderId, _profiles.Values));

    private static void WriteFile(string path, ProviderConfigFile content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(content, JsonOptions));
        File.Move(temp, path, overwrite: true);
    }

    private static ProviderConfigFile? ReadFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            return JsonSerializer.Deserialize<ProviderConfigFile>(File.ReadAllText(path), JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    /// <summary>
    /// 配置文件形状：字段白名单。密钥、请求头、令牌都不在此结构中，
    /// 因此持久化与导出天然不含密钥明文。
    /// </summary>
    internal sealed class ProviderConfigFile
    {
        public string? ActiveProviderId { get; set; }

        public List<ProviderProfileEntry>? Providers { get; set; }

        public static ProviderConfigFile From(string activeProviderId, IEnumerable<ProviderProfile> profiles)
            => new()
            {
                ActiveProviderId = activeProviderId,
                Providers = profiles
                    .OrderBy(profile => profile.Id, StringComparer.Ordinal)
                    .Select(ProviderProfileEntry.From)
                    .ToList()
            };

        /// <summary>只接受字段齐全的档位；缺端点、缺模型或无法解析的条目直接跳过，不让半截配置进入运行链路。</summary>
        public IEnumerable<ProviderProfile> ToProfiles()
        {
            foreach (var entry in Providers ?? [])
            {
                if (!entry.TryToProfile(out var profile))
                {
                    continue;
                }

                yield return profile;
            }
        }
    }

    internal sealed class ProviderProfileEntry
    {
        public string? Id { get; set; }

        public ProviderProtocol Protocol { get; set; } = ProviderProtocol.OpenAiChat;

        public string? BaseUrl { get; set; }

        public string? Model { get; set; }

        public string? CredentialRef { get; set; }

        public ProviderCapabilityEntry? Capabilities { get; set; }

        public ProviderSettingsEntry? Settings { get; set; }

        public static ProviderProfileEntry From(ProviderProfile profile)
            => new()
            {
                Id = profile.Id,
                Protocol = profile.Protocol,
                BaseUrl = profile.BaseUrl,
                Model = profile.Model,
                CredentialRef = profile.CredentialRef,
                Capabilities = ProviderCapabilityEntry.From(profile.Capabilities),
                Settings = ProviderSettingsEntry.From(profile.Settings)
            };

        public bool TryToProfile(out ProviderProfile profile)
        {
            profile = null!;

            if (string.IsNullOrWhiteSpace(Id) || string.IsNullOrWhiteSpace(BaseUrl) || string.IsNullOrWhiteSpace(Model))
            {
                return false;
            }

            var capabilities = Capabilities ?? new ProviderCapabilityEntry();
            var settings = Settings ?? new ProviderSettingsEntry();

            profile = new ProviderProfile(
                Id.Trim(),
                Protocol,
                BaseUrl.Trim(),
                Model.Trim(),
                CredentialRef?.Trim() ?? string.Empty,
                new ProviderCapabilities(
                    capabilities.ToolCalling,
                    capabilities.Streaming,
                    capabilities.ParallelToolCalls,
                    capabilities.MaxContextTokens),
                new ProviderSettings(
                    settings.Temperature,
                    settings.MaxOutputTokens,
                    settings.MaxRetries,
                    settings.RetryBaseDelayMs,
                    settings.TimeoutSeconds is > 0 ? TimeSpan.FromSeconds(settings.TimeoutSeconds.Value) : null));
            return true;
        }
    }

    internal sealed class ProviderCapabilityEntry
    {
        public bool ToolCalling { get; set; }

        public bool Streaming { get; set; } = true;

        public bool ParallelToolCalls { get; set; }

        public int MaxContextTokens { get; set; } = 128_000;

        public static ProviderCapabilityEntry From(ProviderCapabilities capabilities)
            => new()
            {
                ToolCalling = capabilities.ToolCalling,
                Streaming = capabilities.Streaming,
                ParallelToolCalls = capabilities.ParallelToolCalls,
                MaxContextTokens = capabilities.MaxContextTokens
            };
    }

    internal sealed class ProviderSettingsEntry
    {
        public double Temperature { get; set; } = 0.2;

        public int MaxOutputTokens { get; set; } = 4096;

        public int MaxRetries { get; set; } = 3;

        public int RetryBaseDelayMs { get; set; } = 200;

        /// <summary>超时按秒持久化；缺省或非正数表示使用 ProviderSettings 默认超时。</summary>
        public int? TimeoutSeconds { get; set; }

        public static ProviderSettingsEntry From(ProviderSettings settings)
            => new()
            {
                Temperature = settings.Temperature,
                MaxOutputTokens = settings.MaxOutputTokens,
                MaxRetries = settings.MaxRetries,
                RetryBaseDelayMs = settings.RetryBaseDelayMs,
                TimeoutSeconds = settings.Timeout is { } timeout
                    ? (int)Math.Round(timeout.TotalSeconds, MidpointRounding.AwayFromZero)
                    : null
            };
    }
}
