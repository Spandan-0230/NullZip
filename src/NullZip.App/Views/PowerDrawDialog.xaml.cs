using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NullZip.App.Services;
using NullZip.Core.Power;

namespace NullZip.App.Views;

public sealed record PowerDrawChoice(PowerMode Mode, bool ApplyToAll);

public partial class PowerDrawDialog : Window
{
    public PowerPlan PlanEco { get; } = PowerPlanner.Create(PowerMode.Eco);
    public PowerPlan PlanBalanced { get; } = PowerPlanner.Create(PowerMode.Balanced);
    public PowerPlan PlanHigh { get; } = PowerPlanner.Create(PowerMode.High);
    public PowerPlan PlanUnlimited { get; } = PowerPlanner.Create(PowerMode.Unlimited);

    public PowerMode SelectedMode { get; private set; } = PowerMode.Balanced;
    public bool RememberChoice => RememberCheck.IsChecked == true;

    private PowerDrawDialog()
    {
        InitializeComponent();
    }

    private PowerDrawDialog(string jobTitle, string jobDetail, JobKind kind, AppSettings settings, int archiveCount) : this()
    {
        DataContext = this;
        JobTitleText.Text = jobTitle;
        JobDetailText.Text = jobDetail;
        JobIcon.Data = (Geometry)FindResource(kind switch
        {
            JobKind.Create => "IconArchive",
            JobKind.Extract => "IconExtract",
            _ => "IconShield"
        });

        ReservationText.Text = PlanUnlimited.ReservationLabel + " · RAM budget enforced per job";
        if (archiveCount > 1)
        {
            BatchScopeRow.Visibility = Visibility.Visible;
            ApplyToAllCheck.Content = $"Use this choice for all {archiveCount} archives";
            ApplyToAllCheck.IsChecked = true;
        }

        RememberCheck.IsChecked = settings.RememberPowerChoice;

        var initial = settings.ResolveDefaultPowerMode();
        SelectMode(initial, focus: false);
        Loaded += (_, _) => FocusSelectedCard();
    }

    /// <summary>
    /// Shows the mandatory Power Draw prompt. Returns null if the user cancels.
    /// Remembering a choice only pre-selects it next time; this prompt is always shown.
    /// </summary>
    public static PowerMode? Prompt(Window? owner, string jobTitle, string jobDetail, JobKind kind, AppSettings settings)
    {
        return PromptBatch(owner, jobTitle, jobDetail, kind, settings, archiveCount: 1)?.Mode;
    }

    /// <summary>
    /// Shows the mandatory Power Draw prompt. For multi-archive jobs the dialog offers a shared
    /// choice for all archives or one choice per archive.
    /// </summary>
    public static PowerDrawChoice? PromptBatch(Window? owner, string jobTitle, string jobDetail, JobKind kind, AppSettings settings, int archiveCount)
    {
        var dialog = new PowerDrawDialog(jobTitle, jobDetail, kind, settings, archiveCount);
        if (owner is not null && owner.IsVisible)
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        if (dialog.ShowDialog() != true)
        {
            return null;
        }

        var mode = dialog.SelectedMode;
        var applyToAll = archiveCount <= 1 || dialog.ApplyToAllCheck.IsChecked == true;
        if (dialog.RememberChoice)
        {
            settings.RememberPowerChoice = true;
            settings.RememberedPowerMode = mode.ToString();
        }
        else
        {
            settings.RememberPowerChoice = false;
        }

        AppServices.SaveSettings();
        return new PowerDrawChoice(mode, applyToAll);
    }

    private void SelectMode(PowerMode mode, bool focus)
    {
        SelectedMode = mode;
        switch (mode)
        {
            case PowerMode.Eco:
                EcoCard.IsChecked = true;
                break;
            case PowerMode.High:
                HighCard.IsChecked = true;
                break;
            case PowerMode.Unlimited:
                UnlimitedCard.IsChecked = true;
                break;
            default:
                BalancedCard.IsChecked = true;
                break;
        }

        UpdateSummary();
        if (focus)
        {
            FocusSelectedCard();
        }
    }

    private void FocusSelectedCard()
    {
        FrameworkElement card = SelectedMode switch
        {
            PowerMode.Eco => EcoCard,
            PowerMode.High => HighCard,
            PowerMode.Unlimited => UnlimitedCard,
            _ => BalancedCard
        };
        card.Focus();
    }

    private void UpdateSummary()
    {
        var plan = PowerPlanner.Create(SelectedMode);
        SelectionSummary.Text = $"{plan.Name} · {plan.Summary}";
    }

    private void OnModeChecked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || SelectionSummary is null || sender is not RadioButton { Tag: string tag })
        {
            return;
        }

        if (Enum.TryParse<PowerMode>(tag, out var mode))
        {
            SelectedMode = mode;
            UpdateSummary();
        }
    }

    private void OnStart(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
            }
            catch
            {
                // Dragging is a convenience only.
            }
        }
    }
}
