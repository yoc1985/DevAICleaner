using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using DevAICleaner.Windows.RuleEditing;
using Microsoft.Win32;

namespace DevAICleaner.Desktop.RuleEditor;

public partial class RuleEditorView : UserControl
{
    private readonly RuleEditorModel model;
    private readonly Func<Window, string?> chooseFolder;

    public RuleEditorView(Func<DetectionCatalogStore> createStore, Func<Window, string?>? chooseFolder = null)
    {
        ArgumentNullException.ThrowIfNull(createStore);
        model = new(createStore);
        this.chooseFolder = chooseFolder ?? ChooseFolder;
        InitializeComponent();
        DataContext = model;
        model.PreferencesChanged += (_, args) => PreferencesChanged?.Invoke(this, args);
        model.PropertyChanged += ReportLiveText;
    }

    /// <summary>
    /// Raised synchronously on the dispatcher. Checking precedes native preference I/O and closes
    /// the editor's availability gate. On Saved or a changed Refreshed revision, invalidate old
    /// scan/action state and retire old MCP generations before making args.Snapshot usable.
    /// Failed supplies no usable revision. Handlers must not throw.
    /// </summary>
    public event EventHandler<RuleEditorPreferencesEventArgs>? PreferencesChanged;

    /// <summary>Null before load, while checking/notifying, and after a preference I/O failure.</summary>
    public CatalogSnapshot? AvailableSnapshot
    {
        get { Dispatcher.VerifyAccess(); return model.AvailableSnapshot; }
    }

    /// <summary>
    /// Explicit initial load or reload. A successful reload replaces the draft; a failed reload
    /// retains it and the last valid snapshot. Call on the owning dispatcher and await completion.
    /// Requests that arrive while another preferences operation is busy are ignored.
    /// </summary>
    public Task RefreshAsync() => OnDispatcher(model.RefreshAsync);

    private Task OnDispatcher(Func<Task> operation)
    {
        Dispatcher.VerifyAccess();
        return SynchronizationContext.Current is DispatcherSynchronizationContext
            ? operation()
            : Dispatcher.InvokeAsync(operation).Task.Unwrap();
    }

    private async void ReloadClick(object sender, RoutedEventArgs args) => await RefreshAsync();
    private async void SaveClick(object sender, RoutedEventArgs args) => await OnDispatcher(model.SaveAsync);
    private void AddClick(object sender, RoutedEventArgs args) => model.Add();
    private void DuplicateClick(object sender, RoutedEventArgs args) => model.Duplicate();
    private void RemoveClick(object sender, RoutedEventArgs args) => model.Remove();
    private void RestoreClick(object sender, RoutedEventArgs args) => model.RestoreFactory();
    private void SampleChanged(object sender, RoutedEventArgs args) => model.ClearPreview();

    private void PickFolderClick(object sender, RoutedEventArgs args)
    {
        if (!model.CanEditSelected || model.Selected is not { IsDirectoryRoot: true } row)
            return;
        if (Window.GetWindow(this) is not { } owner)
        {
            model.ShowEditError("El selector de carpetas necesita una ventana. También puede escribir la ruta.");
            return;
        }
        try
        {
            if (chooseFolder(owner) is { } path && model.CanEditSelected && ReferenceEquals(model.Selected, row)
                && row.IsDirectoryRoot)
                row.Target = path;
        }
        catch (Exception ex) when (ex is Win32Exception or COMException or InvalidOperationException)
        {
            model.ShowEditError("No se pudo abrir el selector de carpetas. Puede escribir la ruta.");
        }
    }

    private static string? ChooseFolder(Window owner)
    {
        var dialog = new OpenFolderDialog { Title = "Elija una carpeta para la regla de búsqueda", Multiselect = false };
        return dialog.ShowDialog(owner) == true ? dialog.FolderName : null;
    }

    private void PreviewClick(object sender, RoutedEventArgs args)
    {
        if (model.Selected?.Mode is not { } mode)
        {
            model.ShowEditError("Seleccione un modo de búsqueda para previsualizar la regla.");
            return;
        }

        const int maxSampleHours = 876_000;
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset? lastWrite = null;
        if (SampleAge.Text.Length != 0)
        {
            if (!RuleDraft.TryNumber(SampleAge.Text, maxSampleHours, out var hours))
            {
                model.ShowEditError($"Indique una antigüedad de muestra entera de 0 a {maxSampleHours} horas o déjela en blanco.");
                return;
            }
            lastWrite = now.AddHours(-hours);
        }
        model.Preview(new(mode, SampleRoot.Text, SamplePath.Text, SampleDirectory.IsChecked == true,
            lastWrite, now, SampleTemp.Text.Length == 0 ? null : SampleTemp.Text, SampleMarker.IsChecked == true));
    }

    private void ReportLiveText(object? sender, PropertyChangedEventArgs args)
    {
        var line = args.PropertyName switch
        {
            nameof(RuleEditorModel.Error) when model.Error.Length != 0 => ErrorLine,
            nameof(RuleEditorModel.StatusText) => StatusLine,
            nameof(RuleEditorModel.PreviewText) when model.PreviewText.Length != 0 => PreviewLine,
            _ => null
        };
        if (line is not null && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                UIElementAutomationPeer.CreatePeerForElement(line)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged));
    }
}
