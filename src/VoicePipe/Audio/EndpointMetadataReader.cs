using Microsoft.Win32;

namespace VoicePipe.Audio;

/// <summary>
/// 读取 Windows MMDevices 端点登记的真实 PnP / 驱动元数据，严格区分硬件驱动身份键与可被用户改名的显示名键。
/// </summary>
internal static class EndpointMetadataReader
{
    private const string AudioEndpointRegistryPath =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio";

    // 精确的 Windows 硬件/驱动身份字符串 PROPERTYKEY（排除显示名键 ,2 / ,6、泛枚举名 ,24=ROOT 与无效 DWORD 键 ,22）：
    private static readonly HashSet<string> DriverIdentityExactKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "{b3f8fa53-0004-438e-9003-51a46e139bfc},2",
        "{83da6326-97a6-4088-9453-a1923f573b29},3",
        "{a8b865dd-2e3d-4094-ad97-e593a70c75d6},5",
        "{a8b865dd-2e3d-4094-ad97-e593a70c75d6},6",
        "{a8b865dd-2e3d-4094-ad97-e593a70c75d6},8",
        "{a45c254e-df1c-4efd-8020-67d146a850e0},6",
        "{233164c8-1b2c-4c7d-bc68-b671687a2567},1",
    };

    public static string GetRenderEndpointMetadata(string endpointId)
        => TryGetRenderEndpointMetadata(endpointId, out string metadata, out _) ? metadata : string.Empty;

    internal static bool IsDriverIdentityPropertyKey(string propertyKeyName)
        => !string.IsNullOrWhiteSpace(propertyKeyName) && DriverIdentityExactKeys.Contains(propertyKeyName);

    internal static bool TryGetRenderEndpointDriverMetadata(string endpointId, out string driverMetadata)
        => TryGetEndpointMetadata("Render", endpointId, driverIdentityOnly: true, out driverMetadata, out _);

    internal static bool TryGetRenderEndpointMetadata(string endpointId, out string metadata, out bool hasDriverIdentity)
        => TryGetEndpointMetadata("Render", endpointId, driverIdentityOnly: false, out metadata, out hasDriverIdentity);

    internal static bool IsWindowsEndpointId(string? endpointId)
        => !string.IsNullOrWhiteSpace(endpointId) && TryGetEndpointGuid(endpointId, out _);

    private static bool TryGetEndpointMetadata(
        string flow,
        string endpointId,
        bool driverIdentityOnly,
        out string metadata,
        out bool hasDriverIdentity)
    {
        metadata = string.Empty;
        hasDriverIdentity = false;
        if (!TryGetEndpointGuid(endpointId, out string guid)) return false;

        try
        {
            using RegistryKey? properties = Registry.LocalMachine.OpenSubKey(
                $"{AudioEndpointRegistryPath}\\{flow}\\{guid}\\Properties");
            if (properties == null) return false;

            var values = new List<string>();
            foreach (string name in properties.GetValueNames())
            {
                bool isDriverKey = IsDriverIdentityPropertyKey(name);
                if (driverIdentityOnly && !isDriverKey) continue;

                object? raw = properties.GetValue(name);
                if (raw is string value && !string.IsNullOrWhiteSpace(value))
                {
                    values.Add(value);
                    if (isDriverKey) hasDriverIdentity = true;
                }
                else if (raw is string[] multi)
                {
                    foreach (string item in multi)
                    {
                        if (!string.IsNullOrWhiteSpace(item))
                        {
                            values.Add(item);
                            if (isDriverKey) hasDriverIdentity = true;
                        }
                    }
                }
            }
            metadata = string.Join(" ", values);
            return driverIdentityOnly ? hasDriverIdentity : values.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetEndpointGuid(string endpointId, out string guid)
    {
        guid = string.Empty;
        int start = endpointId.LastIndexOf('{');
        if (start < 0 || !endpointId.EndsWith('}')) return false;

        string candidate = endpointId[start..];
        if (!Guid.TryParse(candidate, out _)) return false;
        guid = candidate;
        return true;
    }
}
