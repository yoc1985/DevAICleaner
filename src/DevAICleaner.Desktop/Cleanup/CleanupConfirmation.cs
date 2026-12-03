using System.Windows;

namespace DevAICleaner.Desktop.Cleanup;

internal static class CleanupConfirmation
{
    // The true result is returned only to this caller, for this presentation. Closing the
    // window or setting DialogResult without the named action cannot confer local consent.
    internal static bool ShowOwned(Window owner, CleanupReviewBinding binding)
    {
        owner.VerifyAccess();
        binding.VerifyAccess();
        if (!owner.IsVisible || !binding.TryBeginPresentation())
            return false;

        var dialog = new CleanupConfirmationDialog(binding) { Owner = owner };
        var activated = false;
        dialog.ActionButton.Click += OnNamedAction;
        try { return dialog.ShowDialog() == true && activated && binding.CanConfirm; }
        finally { dialog.ActionButton.Click -= OnNamedAction; }

        void OnNamedAction(object sender, RoutedEventArgs args)
        {
            if (ReferenceEquals(args.Source, dialog.ActionButton) && binding.CanConfirm)
            {
                activated = true;
                dialog.DialogResult = true;
            }
        }
    }
}
