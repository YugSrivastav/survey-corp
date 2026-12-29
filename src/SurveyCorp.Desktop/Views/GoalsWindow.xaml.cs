using System.Windows;
using System.Windows.Controls;
using SurveyCorp.Core.Models;
using SurveyCorp.Desktop.Platform;

namespace SurveyCorp.Desktop.Views;

public partial class GoalsWindow : System.Windows.Window
{
    private readonly TrackerCoordinator _coordinator;

    public GoalsWindow(TrackerCoordinator coordinator)
    {
        InitializeComponent();
        _coordinator = coordinator;

        var s = _coordinator.Settings;
        AmbitionBox.Text = s.LifeAmbition;
        WhyBox.Text = s.WhyItMatters;
        DistractionsBox.Text = s.DistractionsToAvoid;
        RefreshList();
    }

    private void OnSaveCompassClick(object sender, RoutedEventArgs e)
    {
        var updated = _coordinator.Settings with
        {
            LifeAmbition = AmbitionBox.Text.Trim(),
            WhyItMatters = WhyBox.Text.Trim(),
            DistractionsToAvoid = DistractionsBox.Text.Trim()
        };
        _coordinator.UpdateSettings(updated);
        CompassStatusText.Text = "Saved locally.";
    }

    private void RefreshList()
    {
        GoalsPanel.Children.Clear();
        var goals = _coordinator.Store.GetGoals(includeArchived: true);
        if (goals.Count == 0)
        {
            GoalsPanel.Children.Add(new TextBlock
            {
                Text = "No goals saved yet. Add a daily focus goal above.",
                Foreground = (System.Windows.Media.Brush)FindResource("TextMutedBrush"),
                Margin = new Thickness(2, 6, 0, 0)
            });
            return;
        }

        foreach (var g in goals)
        {
            var card = new Border
            {
                Background = (System.Windows.Media.Brush)FindResource("CardBrush"),
                BorderBrush = (System.Windows.Media.Brush)FindResource("CardBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 11, 14, 11),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel();
            info.Children.Add(new TextBlock { Text = g.Title, FontSize = 13.5, FontWeight = FontWeights.Medium, Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush") });
            var meta = $"{g.Kind} · {g.Status}";
            if (g.TargetMinutes.HasValue) meta += $" · Target {g.TargetMinutes}m";
            if (g.TargetDate.HasValue) meta += $" · {g.TargetDate:yyyy-MM-dd}";
            info.Children.Add(new TextBlock { Text = meta, FontSize = 11.5, Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush"), Margin = new Thickness(0, 3, 0, 0) });

            var actions = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (g.Status == GoalStatus.Active)
            {
                var doneBtn = new System.Windows.Controls.Button { Content = "Done", Style = (Style)FindResource("GhostButton"), Margin = new Thickness(0, 0, 6, 0), Padding = new Thickness(10, 4, 10, 4) };
                doneBtn.Click += (_, _) => { _coordinator.Store.UpsertGoal(g with { Status = GoalStatus.Completed, UpdatedUtc = DateTimeOffset.UtcNow }); RefreshList(); };
                actions.Children.Add(doneBtn);

                var archBtn = new System.Windows.Controls.Button { Content = "Archive", Style = (Style)FindResource("GhostButton"), Margin = new Thickness(0, 0, 6, 0), Padding = new Thickness(10, 4, 10, 4) };
                archBtn.Click += (_, _) => { _coordinator.Store.UpsertGoal(g with { Status = GoalStatus.Archived, UpdatedUtc = DateTimeOffset.UtcNow }); RefreshList(); };
                actions.Children.Add(archBtn);
            }

            var delBtn = new System.Windows.Controls.Button { Content = "Delete", Style = (Style)FindResource("DangerButton"), Padding = new Thickness(10, 4, 10, 4) };
            delBtn.Click += (_, _) => { _coordinator.Store.DeleteGoal(g.Id); RefreshList(); };
            actions.Children.Add(delBtn);

            Grid.SetColumn(actions, 1);
            grid.Children.Add(info);
            grid.Children.Add(actions);
            card.Child = grid;
            GoalsPanel.Children.Add(card);
        }
    }

    private void OnAddGoalClick(object sender, RoutedEventArgs e)
    {
        var title = TitleBox.Text.Trim();
        if (string.IsNullOrEmpty(title)) return;
        var kind = KindCombo.SelectedIndex == 0 ? GoalKind.Ambition : GoalKind.Daily;
        int? targetMinutes = int.TryParse(TargetMinutesBox.Text, out var m) && m > 0 ? m : null;
        var now = DateTimeOffset.UtcNow;
        _coordinator.Store.UpsertGoal(new GoalItem
        {
            Title = title,
            Kind = kind,
            TargetDate = kind == GoalKind.Daily ? DateOnly.FromDateTime(DateTime.Now) : null,
            TargetMinutes = kind == GoalKind.Daily ? targetMinutes : null,
            Status = GoalStatus.Active,
            CreatedUtc = now,
            UpdatedUtc = now
        });
        TitleBox.Text = string.Empty;
        RefreshList();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
