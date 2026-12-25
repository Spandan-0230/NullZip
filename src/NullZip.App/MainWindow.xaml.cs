using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using NullZip.App.Services;
using NullZip.App.ViewModels;
using NullZip.Core.Models;

namespace NullZip.App;

public partial class MainWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private readonly Dictionary<RadioButton, NavPage> _navMap;
    private MainViewModel? _viewModel;
    private bool _syncingNav;

    public MainWindow()
    {
        InitializeComponent();

        _navMap = new Dictionary<RadioButton, NavPage>
        {
            [NavHome] = NavPage.Home,
            [NavCreate] = NavPage.Create,
            [NavBrowse] = NavPage.Browse,
            [NavTools] = NavPage.Tools,
            [NavQueue] = NavPage.Queue,
            [NavSettings] = NavPage.Settings
        };

        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => SyncNav();
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            var dark = 1;
            DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
            var round = 2;
            DwmSetWindowAttribute(handle, DwmwaWindowCornerPreference, ref round, sizeof(int));
        }
        catch
        {
            // DWM styling is cosmetic and unavailable on older Windows builds.
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.NavigationChanged -= OnNavigationChanged;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.PaletteOpened -= OnPaletteOpened;
        }

        _viewModel = e.NewValue as MainViewModel;
        if (_viewModel is not null)
        {
            _viewModel.NavigationChanged += OnNavigationChanged;
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.PaletteOpened += OnPaletteOpened;
            SyncNav();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.MotionEnabled))
        {
            // Progress bars bind AnimateSheen directly; nothing else to push here.
        }
    }

    private void OnNavigationChanged()
    {
        SyncNav();
        AnimatePage();
    }

    private void AnimatePage()
    {
        if (_viewModel is null || !_viewModel.MotionEnabled)
        {
            return;
        }

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        PageHost.BeginAnimation(OpacityProperty, fade);
    }

    private void SyncNav()
    {
        if (_viewModel is null || !_navMap.ContainsKey(NavHome))
        {
            return;
        }

        _syncingNav = true;
        try
        {
            foreach (var pair in _navMap)
            {
                pair.Key.IsChecked = pair.Value == _viewModel.CurrentSection;
            }
        }
        finally
        {
            _syncingNav = false;
        }
    }

    private void OnNavChecked(object sender, RoutedEventArgs e)
    {
        if (_syncingNav || DataContext is not MainViewModel vm || sender is not RadioButton button || !_navMap.TryGetValue(button, out var page))
        {
            return;
        }

        vm.Navigate(page);
    }

    private void OnOpenPaletteClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.OpenPalette();
        }
    }

    private void OnPaletteOpened()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            PaletteInput.Focus();
            Keyboard.Focus(PaletteInput);
            PaletteInput.SelectAll();
        }));
    }

    private void OnPaletteBackdropClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            vm.ClosePalette();
        }
    }

    private void OnPaletteKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Down:
                vm.MovePaletteSelection(1);
                e.Handled = true;
                break;
            case Key.Up:
                vm.MovePaletteSelection(-1);
                e.Handled = true;
                break;
            case Key.PageDown:
                vm.MovePaletteSelection(5);
                e.Handled = true;
                break;
            case Key.PageUp:
                vm.MovePaletteSelection(-5);
                e.Handled = true;
                break;
            case Key.Enter:
                vm.ExecutePaletteSelection();
                e.Handled = true;
                break;
            case Key.Escape:
                vm.ClosePalette();
                e.Handled = true;
                break;
        }
    }

    private void OnPaletteSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PaletteList.SelectedItem is not null)
        {
            PaletteList.ScrollIntoView(PaletteList.SelectedItem);
        }
    }

    private void OnPaletteListClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(PaletteList, source) is ListBoxItem { DataContext: PaletteCommand command })
        {
            vm.SelectedPaletteCommand = command;
            vm.ExecutePaletteSelection();
            e.Handled = true;
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        var modifiers = Keyboard.Modifiers;
        if (e.Key == Key.K && modifiers == ModifierKeys.Control)
        {
            if (vm.IsPaletteOpen)
            {
                vm.ClosePalette();
            }
            else
            {
                vm.OpenPalette();
            }
            e.Handled = true;
            return;
        }

        if (vm.IsPaletteOpen)
        {
            if (e.Key == Key.Escape)
            {
                vm.ClosePalette();
                e.Handled = true;
            }
            return;
        }

        if (modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.O:
                    vm.Browse.OpenCommand.Execute(null);
                    e.Handled = true;
                    break;
                case Key.N:
                    vm.Navigate(NavPage.Create);
                    e.Handled = true;
                    break;
                case Key.OemComma:
                    vm.Navigate(NavPage.Settings);
                    e.Handled = true;
                    break;
            }
        }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (MaximizeIcon is null)
        {
            return;
        }

        MaximizeIcon.Data = (Geometry)FindResource(WindowState == WindowState.Maximized ? "IconRestore" : "IconMaximize");
    }

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (DataContext is not MainViewModel vm || e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0)
        {
            return;
        }

        e.Handled = true;
        if (vm.CurrentSection == NavPage.Create)
        {
            vm.Create.AddSources(files);
            return;
        }

        if (vm.CurrentSection == NavPage.Home)
        {
            vm.Home.HandleDroppedPaths(files);
            return;
        }

        if (vm.CurrentSection == NavPage.Tools)
        {
            vm.Tools.AddDroppedPaths(files);
            return;
        }

        if (files.Length == 1 && File.Exists(files[0]) && ArchiveFormatCatalog.IsSupportedArchiveExtension(files[0]))
        {
            _ = vm.OpenArchiveInBrowseAsync(files[0]);
            return;
        }

        vm.Navigate(NavPage.Create);
        vm.Create.AddSources(files);
    }
}
