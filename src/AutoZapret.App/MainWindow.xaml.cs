using System.Windows;

namespace AutoZapret.App;

public partial class MainWindow : Window
{
    private readonly WindowAppearanceController _appearance;
    public MainViewModel ViewModel { get; } = new();
    public MainWindow()
    {
        var appearance = SystemAppearance.Read();
        SystemAppearancePalette.Apply(Application.Current.Resources, appearance);
        InitializeComponent();
        DataContext = ViewModel;
        InitializeEffects();
        _appearance = new WindowAppearanceController(this, appearance);
    }

    private void OpenServicesPage_OnClick(object sender, RoutedEventArgs e) =>
        ViewModel.SelectedPageIndex = 2;
}
