using System.Windows;
using System.Windows.Controls;
using SurveyCorp.Core.Models;
using SurveyCorp.Desktop.Platform;

namespace SurveyCorp.Desktop.Views;

public partial class InboxWindow : System.Windows.Window
{
    private readonly TrackerCoordinator _coordinator;
    private string _tab = "ready";

    public InboxWindow(TrackerCoordinator coordinator)
    {
        InitializeComponent();
        _coordinator = coordinator;
        Refresh();
    }

    private void OnTabReadyClick(object sender, RoutedEventArgs e) { _tab = "ready"; UpdateTabs(); Refresh(); }
    private void OnTabScheduledClick(object sender, RoutedEventArgs e) { _tab = "scheduled"; UpdateTabs(); Refresh(); }
    private void OnTabHistoryClick(object sender, RoutedEventArgs e) { _tab = "history"; UpdateTabs(); Refresh(); }

    private void UpdateTabs()
    {
        var p = (Style)FindResource("PrimaryButton");
        var g = (Style)FindResource("GhostButton");
        TabReadyBtn.Style = _tab == "ready" ? p : g;
        TabScheduledBtn.Style = _tab == "scheduled" ? p : g;
        TabHistoryBtn.Style = _tab == "history" ? p : g;
    }

    private void Refresh()
    {
        var adapt = _coordinator.Store.GetAdaptationState();
        AdaptationText.Text =
            $"Tone: {adapt.CurrentTone} · Cooldown: {adapt.MinCooldownSeconds / 60}m · Cap: {adapt.DailyCap}/day · Delay: {adapt.TimingDelaySeconds}s\n{adapt.LastChangeReason}";

        ItemsPanel.Children.Clear();
        var nowUtc = DateTimeOffset.UtcNow;
        var all = _coordinator.Store.GetInboxItems(includeClosed: true);
        var items = _tab switch
        {
            "scheduled" => all.Where(x => x.State == InboxItemState.Pending && x.EligibleAfterUtc > nowUtc).ToList(),
            "history" => all.Where(x => x.State != InboxItemState.Pending).OrderByDescending(x => x.AnsweredUtc ?? x.CreatedUtc).Take(30).ToList(),
            _ => all.Where(x => x.State == InboxItemState.Pending && x.EligibleAfterUtc <= nowUtc).ToList()
        };
        if (items.Count == 0)
        {
            var emptyMsg = _tab switch
            {
                "scheduled" => "No future-scheduled check-ins waiting.",
                "history" => "No resolved inbox items yet.",
                _ => "All quiet — no pending follow-ups, clarifications, or reflections right now."
            };
            ItemsPanel.Children.Add(new TextBlock
            {
                Text = emptyMsg,
                Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush"),
                Margin = new Thickness(0, 18, 0, 0)
            });
            return;
        }

        foreach (var item in items)
        {
            var card = new Border
            {
                Background = (System.Windows.Media.Brush)FindResource("CardBrush"),
                BorderBrush = (System.Windows.Media.Brush)FindResource("CardBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 0, 10)
            };

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = $"{item.Kind.ToString().ToUpperInvariant()} · Uncertainty {item.Uncertainty * 100:F0}%",
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush")
            });
            stack.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"),
                Margin = new Thickness(0, 4, 0, 4)
            });
            stack.Children.Add(new TextBlock
            {
                Text = item.Message,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush")
            });
            if (!string.IsNullOrWhiteSpace(item.EvidenceSummary))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = $"Evidence: {item.EvidenceSummary}",
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush"),
                    Margin = new Thickness(0, 6, 0, 8)
                });
            }

            var buttons = new WrapPanel();
            if (item.Kind == InboxItemKind.Reflection)
            {
                AddActionButton(buttons, item.Id, "Accept target", "accept", isPrimary: true);
                AddActionButton(buttons, item.Id, "Incorrect", "incorrect");
                AddActionButton(buttons, item.Id, "Dismiss", "dismiss");
            }
            else if (item.Kind == InboxItemKind.FollowUp)
            {
                AddActionButton(buttons, item.Id, "Finished", "finished", isPrimary: true);
                AddActionButton(buttons, item.Id, "Partly", "partly");
                AddActionButton(buttons, item.Id, "Stopped", "stopped");
                AddActionButton(buttons, item.Id, "Unrelated", "unrelated");
                AddActionButton(buttons, item.Id, "Dismiss", "dismiss");
            }
            else
            {
                AddActionButton(buttons, item.Id, "Helpful", "helpful", isPrimary: true);
                AddActionButton(buttons, item.Id, "Unhelpful", "unhelpful");
                AddActionButton(buttons, item.Id, "Dismiss", "dismiss");
            }

            stack.Children.Add(buttons);
            card.Child = stack;
            ItemsPanel.Children.Add(card);
        }
    }

    private void AddActionButton(WrapPanel panel, long itemId, string label, string responseKind, bool isPrimary = false)
    {
        var btn = new System.Windows.Controls.Button
        {
            Content = label,
            Style = (Style)FindResource(isPrimary ? "PrimaryButton" : "GhostButton"),
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 6, 4)
        };
        btn.Click += (_, _) =>
        {
            _coordinator.RespondToInboxItem(itemId, responseKind);
            Refresh();
        };
        panel.Children.Add(btn);
    }

    private void OnResetAdaptationClick(object sender, RoutedEventArgs e)
    {
        _coordinator.ResetAdaptation();
        Refresh();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
