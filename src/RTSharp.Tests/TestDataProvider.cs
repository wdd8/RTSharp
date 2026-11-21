using Microsoft.Extensions.Configuration;

using RTSharp.Plugin;
using RTSharp.Shared.Abstractions;

namespace RTSharp.Tests;

/// <summary>
/// Data provider that only owns torrents; none of its plugin is loaded
/// </summary>
internal sealed class TestDataProvider() : RTSharpDataProvider(
    new RTSharpPlugin(null!, null, new ConfigurationBuilder().Build(), "", Guid.NewGuid(), AppContext.BaseDirectory, typeof(PluginConfigContainer<PluginInstanceConfig>)),
    null!)
{
    public override IPluginConfigContainer<DataProviderInstanceConfig> Config { get; } = new PluginConfigContainer<DataProviderInstanceConfig> {
        Plugin = new DataProviderInstanceConfig {
            Path = "",
            Name = "Test",
            InstanceId = Guid.NewGuid(),
            ProviderName = "test",
            ServerId = "test",
            Color = null
        }
    };
}
