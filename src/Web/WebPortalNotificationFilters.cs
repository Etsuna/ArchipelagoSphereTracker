using System.Text.Json;
using ArchipelagoSphereTracker.src.Resources;

public static class WebPortalNotificationFilters
{
    public static string Script
    {
        get
        {
            string Text(string key) => Resource.ResourceManager.GetString(key) ?? key;
            var labels = Enumerable.Range(0,32).Select(value => value == 0 ? Text("None") : string.Join(" + ",
                new[] { (1,"Filler"),(16,"Trap"),(4,"Useful"),(8,"Required"),(2,"Progression") }
                    .Where(bit => (value & bit.Item1) != 0).Select(bit => Text(bit.Item2)))).ToArray();
            return $$"""
                const notificationFilterLabels = {{JsonSerializer.Serialize(labels)}};
                const createNotificationFilterSelect = value => {
                  const select = document.createElement('select');
                  const current = Number(value || '0');
                  notificationFilterLabels.forEach((label, flag) => {
                    const option = document.createElement('option');
                    option.value = String(flag); option.textContent = label;
                    select.appendChild(option);
                  });
                  select.value = String(current);
                  return select;
                };
                """;
        }
    }
}
