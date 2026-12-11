using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Threading;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Desktop.RuleEditor;
using DevAICleaner.Desktop.Workflow;
using DevAICleaner.Windows.Recycle;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests;

[Collection("Closeout WPF")]
public sealed class IndependentMarkedIntegrationProbe
{
    [Theory]
    [InlineData("remark")]
    [InlineData("scope-before-confirmation")]
    [InlineData("scope-inside-confirmation")]
    public Task MixedMarksAndStaleRecycleAuthorityFailClosed(string scenario) => OnSta(async () =>
    {
        var (root, project, temp) = await InspectionProjectFolderCleanupTests.CreateOwnedProject(build: false);
        using var npm = new InspectionDiagnosticsTests.NpmFixture(project, edited: false);
        var obj = Path.Combine(project, "obj");
        var outside = Path.Combine(root, "sibling.keep");
        File.WriteAllText(outside, "Unselected verifier sentinel.\r\n");
        var settings = Path.Combine(root, "settings.json");
        File.WriteAllText(settings, """{"schemaVersion":1,"disabledRuleIds":[],"protectedPaths":[]}""");
        var store = new DetectionCatalogStore(root);
        var preferences = new InspectionPreferences(() => store);
        preferences.Update(new(RuleEditorChange.Refreshed, CatalogStatus.Ready, null,
            Assert.IsType<CatalogSnapshot>(store.Open().Snapshot)));
        var scanner = WindowsScanner.CreateIsolatedPermanentScanner(
            new ScanProtectionContext(temp, [], settings), TimeProvider.System);
        var before = Seal();
        List<ProjectFolderConfirmation> presentations = [];
        List<(string Path, bool ApprovedOnce, bool ApprovedAgain)> recycle = [];
        var permanent = 0;
        var removeScopeInsidePresenter = false;
        InspectionViewModel model = null!;
        using var view = new InspectionView(scanner, null, null, null,
            testFilePicker: (_, _) => throw new InvalidOperationException("No picker in this probe."),
            projectFolders: new(scanner.InspectDotnetCleanupFoldersAsync,
                new InspectionProjectFolderCleanup(scanner, (target, approve, _) =>
                {
                    recycle.Add((target.Path, approve(), approve()));
                    return Task.FromResult(new RecycleResult(RecycleStatus.Recycled, "Recorded only; no Shell move."));
                }),
                (_, _, _, _, _) =>
                {
                    permanent++;
                    throw new InvalidOperationException("Permanent transport can only record an unexpected attempt.");
                }),
            testProjectFolderPresenter: item =>
            {
                presentations.Add(item);
                if (removeScopeInsidePresenter)
                    model.RemoveRoot(project);
                return true;
            });
        var host = new Window { Content = view, Width = 860, Height = 620, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            host.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            model = Assert.IsType<InspectionViewModel>(view.DataContext);
            model.BindPreferences(preferences);
            var review = model.ReviewMarkedProjectFoldersCommand;
            var recycleCommand = model.ReviewProjectFolderRecycleCommand;
            var permanentCommand = model.ReviewProjectFolderPermanentCommand;
            var requests = new List<Task>();
            var sawPending = false;
            var pendingAction = false;
            var pendingMixed = false;
            model.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName != nameof(model.ProjectFolderGroups) || sawPending) return;
                var rows = model.ProjectFolderGroups.SelectMany(group => group.Folders).ToArray();
                if (rows is not [{ FullPath: var path }] || path != obj) return;
                sawPending = !model.IsScanning;
                pendingAction = recycleCommand.CanExecute(null) || permanentCommand.CanExecute(null);
                review.Execute(null);
                pendingMixed = model.ProjectFolderPreview is not null;
                requests.Add(recycleCommand.ExecuteAsync(new { FullPath = obj }));
                requests.Add(permanentCommand.ExecuteAsync(new { FullPath = obj }));
            };
            await Analyze();
            await Task.WhenAll(requests);
            Assert.True(sawPending);
            Assert.False(pendingAction);
            Assert.False(pendingMixed);
            AssertNoTransport();
            Assert.Empty(presentations);
            var dotnetRow = Row(obj);
            var npmRow = Row(npm.Modules);
            Assert.True(dotnetRow.IsChecked);
            Assert.True(npmRow.IsChecked);
            Assert.True(npmRow.IsNpm);
            Assert.Equal(project, Assert.Single(model.ProjectFolderGroups).ParentPath);
            Assert.Null(model.ProjectFolderPreview);
            await RefuseDirect();

            Review(obj, npm.Modules);
            Assert.Contains("No se actuará sobre ninguna carpeta marcada.", model.ProjectFolderPreview!.Guidance);
            Assert.Contains(npm.Modules, model.ProjectFolderPreview.Guidance);
            await RefuseDirect();
            dotnetRow.IsChecked = false;
            Review(npm.Modules);
            Assert.Contains("Rutas npm de solo inspección:", model.ProjectFolderPreview!.Guidance);
            await RefuseDirect();
            npmRow.IsChecked = false;
            Assert.False(review.CanExecute(null));
            review.Execute(null);
            Assert.Null(model.ProjectFolderPreview);
            await RefuseDirect();

            dotnetRow.IsChecked = true;
            Review(obj);
            Assert.True(recycleCommand.CanExecute(null));
            Assert.True(permanentCommand.CanExecute(null));
            var oldPreview = model.ProjectFolderPreview;
            switch (scenario)
            {
                case "remark":
                    npmRow.IsChecked = true;
                    Assert.Null(model.ProjectFolderPreview);
                    await RefuseDirect();
                    npmRow.IsChecked = false;
                    await RefuseDirect();
                    break;
                case "scope-before-confirmation":
                    model.RemoveRoot(project);
                    Assert.Null(model.ProjectFolderPreview);
                    await RefuseDirect();
                    await Analyze();
                    Row(npm.Modules).IsChecked = false;
                    await RefuseDirect();
                    break;
                case "scope-inside-confirmation":
                    removeScopeInsidePresenter = true;
                    await recycleCommand.ExecuteAsync(null);
                    removeScopeInsidePresenter = false;
                    AssertConfirmation(Assert.Single(presentations));
                    Assert.Empty(model.Roots);
                    Assert.Contains("Solicitud revocada o no validada.", model.ProjectFolderActionReport);
                    AssertNoTransport();
                    Assert.Equal(before, Seal());
                    presentations.Clear();
                    await RefuseDirect();
                    await Analyze();
                    Row(npm.Modules).IsChecked = false;
                    await RefuseDirect();
                    break;
            }

            Review(obj);
            Assert.NotSame(oldPreview, model.ProjectFolderPreview);
            Assert.True(recycleCommand.CanExecute(null));
            await recycleCommand.ExecuteAsync(null);
            AssertConfirmation(Assert.Single(presentations));
            Assert.Equal((obj, true, false), Assert.Single(recycle));
            Assert.Equal(0, permanent);
            Assert.Equal(obj + "\nCarpeta movida a la Papelera.", model.ProjectFolderActionReport);
            Assert.Null(model.ProjectFolderPreview);
            await recycleCommand.ExecuteAsync(new { FullPath = obj });
            Assert.Single(recycle);
            Assert.Single(presentations);
            Assert.Equal(before, Seal());

            async Task Analyze()
            {
                Assert.True(model.AddRoots([project]));
                await model.PrepareScopeCommand.ExecuteAsync(null);
                Assert.Equal(project, Assert.Single(model.EffectiveScope));
                await model.AnalyzeCommand.ExecuteAsync(null);
                Assert.StartsWith("Análisis completo.", model.StatusText);
            }

            void Review(params string[] paths)
            {
                Assert.True(review.CanExecute(null));
                review.Execute(null);
                Assert.Equal(paths.Order(StringComparer.OrdinalIgnoreCase),
                    Assert.IsType<InspectionProjectFolderPreview>(model.ProjectFolderPreview).Paths);
            }

            async Task RefuseDirect()
            {
                var report = model.ProjectFolderActionReport;
                Assert.False(recycleCommand.CanExecute(null));
                Assert.False(permanentCommand.CanExecute(null));
                Assert.False(model.SimulateCommand.CanExecute(null));
                await recycleCommand.ExecuteAsync(new { FullPath = obj });
                await permanentCommand.ExecuteAsync(new { FullPath = obj });
                Assert.Equal(report, model.ProjectFolderActionReport);
                Assert.Empty(presentations);
                AssertNoTransport();
                Assert.Equal(before, Seal());
            }

            void AssertNoTransport()
            {
                Assert.Empty(recycle);
                Assert.Equal(0, permanent);
                Assert.Empty(model.ActionRows);
            }

            InspectionProjectFolderRow Row(string path) => Assert.Single(
                model.ProjectFolderGroups.SelectMany(group => group.Folders), row => row.FullPath == path);

            void AssertConfirmation(ProjectFolderConfirmation confirmation)
            {
                Assert.Equal(obj, confirmation.FullPath);
                Assert.Equal(CleanupAction.Recycle, confirmation.Action);
                Assert.Equal("Mover a la Papelera (sin eliminación definitiva).", confirmation.ActionText);
                Assert.Contains("después de la última comprobación", confirmation.WholeFolderText);
                Assert.Contains("índice y HEAD", confirmation.GitNotice);
            }
        }
        finally { host.Close(); }

        string[] Seal() => Directory.EnumerateDirectories(project, "*", SearchOption.AllDirectories)
            .Select(path => "d " + path).Concat(Directory.EnumerateFiles(project, "*", SearchOption.AllDirectories)
                .Append(outside).Select(path => $"f {path} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))}"))
            .Order(StringComparer.Ordinal).ToArray();
    });

    private static async Task OnSta(Func<Task> check)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            _ = dispatcher.InvokeAsync(async () =>
            {
                try { await check(); completion.SetResult(); }
                catch (Exception error) { completion.SetException(error); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}
