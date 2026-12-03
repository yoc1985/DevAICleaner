using System.Windows;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        var inspection = new InspectionView(new WindowsScanner());
        Content = inspection;
        Closed += (_, _) => inspection.Dispose();
    }
}
