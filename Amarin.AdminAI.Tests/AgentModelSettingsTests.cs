using System.Windows;
using Amarin.Core;
using Amarin.UI;

namespace Amarin.AdminAI.Tests;

[Collection(WpfCollection.Name)]
[Trait(WpfCollection.Category, WpfCollection.Trait)]
public sealed class AgentModelSettingsTests(WpfFixture wpf)
{
    [Fact]
    public void Inheritance_hides_only_agent_tiers_and_preserves_every_binding()
    {
        var root = Directory.CreateTempSubdirectory("amarin-agent-models-");
        try
        {
            wpf.Ui.Invoke(() =>
            {
                using var services = UiServices.Build(root.FullName, "test", new Offline());
                var settings = services.Settings;
                settings.InheritAgentModel = true;
                var slots = new[] { ModelSlot.AgentFast, ModelSlot.AgentLite, ModelSlot.AgentHeavy };
                foreach (var slot in slots)
                {
                    ModelSlots.WriteBinding(settings, slot, new ModelBinding("model-" + slot, "key-" + slot));
                }

                var window = new MainWindow();
                window.AttachServices(services);
                try
                {
                    var page = window.SettingsUi.Page<SettingsModelsPage>();
                    Assert.True(page.InheritAgentModelToggle.IsChecked);
                    Assert.Equal(Visibility.Collapsed, page.AgentModelRows.Visibility);
                    Assert.Equal(Visibility.Visible, page.AgentMemoryCombo.Visibility);
                    Assert.Equal(Visibility.Visible, page.FastModelPicker.Visibility);
                    page.InheritAgentModelToggle.IsChecked = false;
                    Assert.Equal(Visibility.Visible, page.AgentModelRows.Visibility);
                    var fields = new[] { page.AgentFastModelPicker, page.AgentLiteModelPicker, page.AgentHeavyModelPicker };
                    Assert.Equal(slots.Select(slot => "model-" + slot), fields.Select(field => field.SelectedModelId));
                    page.InheritAgentModelToggle.IsChecked = true;
                    Assert.Equal(Visibility.Collapsed, page.AgentModelRows.Visibility);
                    var saved = new AppSettingsStore(root.FullName).Load();
                    Assert.True(saved.InheritAgentModel);
                    foreach (var slot in slots)
                    {
                        Assert.Equal(new ModelBinding("model-" + slot, "key-" + slot), ModelSlots.Binding(saved, slot));
                    }
                }
                finally
                {
                    window.Close();
                }

                return true;
            });
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }
}
