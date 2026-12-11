using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using DevAICleaner.Desktop.Cleanup;

namespace DevAICleaner.Desktop.Workflow;

internal sealed partial class ProjectFolderConfirmationDialog : Window
{
    internal ProjectFolderConfirmationDialog(ProjectFolderConfirmation confirmation)
    {
        InitializeComponent();
        if (confirmation.Action == CleanupAction.Recycle)
        {
            Title = "Mover la carpeta a la Papelera";
            ConfirmButton.Content = "Mover a la Papelera";
            AutomationProperties.SetAutomationId(ConfirmButton, "ProjectFolderConfirmRecycle");
        }
        else if (confirmation.Action != CleanupAction.PermanentDelete)
            throw new ArgumentOutOfRangeException(nameof(confirmation));
        DataContext = confirmation;
        FocusManager.SetFocusedElement(this, CancelButton);
        Loaded += (_, _) => Keyboard.Focus(CancelButton);
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
