using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DevAICleaner.Core;
using DevAICleaner.Core.RuleEditing;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Windows.RuleEditing;
using DevAICleaner.Windows.Scanning;

namespace DevAICleaner.Desktop.Tests.Cleanup;

[Collection("Closeout WPF")]
public sealed class ManualConfirmationOrderTests
{
    private const string RootPath = @"D:\fixture";
    private const string LatinPath = RootPath + @"\ab-cd\ef-gh.tmp";
    private const string HebrewLeaf = "\u05D4\u05D5-\u05D6\u05D7.tmp";
    private const string HebrewPath = RootPath + "\\\u05D0\u05D1-\u05D2\u05D3\\" + HebrewLeaf;
    private const string SiblingPath = RootPath + "\\\u05E9\u05EA-\u05E7\u05E8\\" + HebrewLeaf;
    private const string OrderedPathId = "CleanupConfirmationOrderedPath";
    private const string Available = "Disponible para revisar";
    private const string Unavailable = "No disponible";
    private const string Recheck = "El archivo se volverá a comprobar antes de actuar.";
    private const string Hidden = "Marcado y oculto por el filtro.";
    private const string Refusal = "Solo se admiten archivos .tmp antiguos detectados por la regla de fábrica.";
    private const string Irreversible = "No se puede deshacer";
    private const string Invalidated = "La revisión ya no está vigente. Cancele y vuelva a revisar la selección.";
    private static readonly Rect Client = new(0, 0, 400, 350);

    [Fact]
    public async Task HebrewParentAndLeafReachBothMethodReviewsThroughTheReadOnlyScanner()
    {
        var fixture = Assert.IsType<string>(Environment.GetEnvironmentVariable("DEV_AICLEANER_DESKTOP_FIXTURE_PARENT"));
        Assert.True(Path.IsPathFullyQualified(fixture));
        var drive = new DriveInfo(Path.GetPathRoot(fixture)!);
        Assert.NotEqual(Assert.IsType<string>(Environment.GetEnvironmentVariable("SystemDrive")),
            drive.Name.TrimEnd('\\'), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(DriveType.Fixed, drive.DriveType);
        Assert.Equal("NTFS", drive.DriveFormat);
        for (var directory = new DirectoryInfo(fixture); directory is not null; directory = directory.Parent)
            Assert.False(directory.Attributes.HasFlag(FileAttributes.ReparsePoint));

        var temp = Path.Combine(fixture, $"mr70-admission-{Guid.NewGuid():N}");
        Assert.False(Directory.Exists(temp) || File.Exists(temp));
        var path = Path.Combine(temp, HebrewPath[(RootPath.Length + 1)..]);
        Assert.InRange(path.Length, 1, 259);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const string payload = "Synthetic MR70 review fixture.";
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        using (var writer = new StreamWriter(stream))
            writer.Write(payload);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));

        // The isolated runner owns this fixture. Do not execute either cleanup operation.
        var scanner = WindowsScanner.CreateIsolatedPermanentScanner(new ScanProtectionContext(temp, []), TimeProvider.System);
        var preparation = await scanner.PrepareManualAsync(new ManualScanRequest(CleanMode.General, ManualScopeKind.Folders, [temp]));
        Assert.True(preparation.Status == ScanStatus.Complete, $"Preparation refused: {preparation.Failure}");
        var plan = Assert.IsAssignableFrom<ManualScanPlan>(preparation.Plan);
        var result = await scanner.ScanManualAsync(plan);
        var omissions = string.Join(", ", result.Omissions.Select(entry => $"{entry.Key}={entry.Value}"));
        Assert.True(result.Status == ScanStatus.Complete && result.Items.Length == 1,
            $"Expected one complete factory observation: {result.Status}, count {result.Items.Length}, omissions {omissions}");
        var item = Assert.Single(result.Items);
        Assert.Equal(path, item.FullPath);
        Assert.Equal(CandidateKind.StaleUserTemporaryFile, item.Kind);
        Assert.Same(ScanCatalog.Factory.General, item.Rule);
        Assert.Null(new RecycleCleanupOperation(scanner).ReviewRefusal(plan, item));
        Assert.Null(new PermanentCleanupOperation(scanner).ReviewRefusal(plan, item));
        Assert.Equal(payload, File.ReadAllText(path));
    }

    [Theory]
    [InlineData(false, LatinPath)]
    [InlineData(false, HebrewPath)]
    [InlineData(true, LatinPath)]
    [InlineData(true, HebrewPath)]
    public Task SelectedPathShowsParentThenLeafInVisualOrder(bool permanent, string path) =>
        Inspect(permanent, [path], (dialog, root, _) =>
        {
            Assert.StartsWith(path + Environment.NewLine, dialog.Detail.Text, StringComparison.Ordinal);
            var tokens = PathTokens(path);
            if (OrderedPath(root) is { } ordered)
            {
                var parts = OrderedTokens(ordered, tokens);
                var bounds = parts.Select(part => VisibleBounds(root, part, new Rect(part.RenderSize))).ToArray();
                AssertPrecedes(tokens[^3], bounds[^3], tokens[^1], bounds[^1]);
                AssertTokensPrecede(tokens, bounds);
            }
            else
            {
                var parentStart = RootPath.Length + 1;
                var leafStart = parentStart + tokens[^3].Length + 1;
                // Measure the actual name stem, not the Latin .tmp extension. The extension stays
                // on the right even if the adjacent Hebrew names trade places across the backslash.
                var parent = RawBounds(root, dialog.Detail, parentStart, tokens[^3].Length);
                var leafStem = RawBounds(root, dialog.Detail, leafStart, tokens[^1].Length - ".tmp".Length);
                AssertPrecedes(tokens[^3], parent, tokens[^1], leafStem);
                var start = 0;
                var bounds = new Rect[tokens.Length];
                for (var index = 0; index < tokens.Length; index++)
                {
                    bounds[index] = RawBounds(root, dialog.Detail, start, tokens[index].Length);
                    start += tokens[index].Length;
                }
                AssertTokensPrecede(tokens, bounds);
            }
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ChangingSelectedEntryPreservesReviewOrderAndExactAccessibleText(bool permanent) =>
        Inspect(permanent, [HebrewPath, SiblingPath, LatinPath], async (dialog, root, binding) =>
        {
            Assert.Equal(0, dialog.Paths.SelectedIndex);
            Assert.Equal(SelectionMode.Single, dialog.Paths.SelectionMode);
            Assert.Equal(RootPath, Assert.Single(dialog.Scope.Items.Cast<string>()));
            Assert.Single(Descendants(root).OfType<Label>(), label => ReferenceEquals(label.Target, dialog.Detail));
            Assert.Equal("CleanupConfirmationDetail", AutomationProperties.GetAutomationId(dialog.Detail));

            var review = binding.Review;
            string[] paths = [HebrewPath, SiblingPath, LatinPath]; // Deliberately not ordinal path order.
            foreach (var index in new[] { 0, 1, 2, 0 })
            {
                dialog.Paths.SelectedIndex = index;
                await Layout(root);
                Assert.Same(review.Entries[index], dialog.Paths.SelectedItem);
                Assert.Equal(paths, dialog.Paths.Items.Cast<CleanupReviewEntry>().Select(row => row.Original.FullPath));
                for (var row = 0; row < paths.Length; row++)
                    Assert.Same(review.Entries[row], dialog.Paths.Items[row]);

                var status = index == 2 ? $"{Unavailable}: {Refusal}" : $"{Available}: {Recheck}";
                AssertLiteral(dialog.Detail, paths[index], status, index == 1 ? Hidden : null);
                if (OrderedPath(root) is { } ordered)
                    OrderedTokens(ordered, PathTokens(paths[index]));
                Assert.True(dialog.ActionButton.IsEnabled); // Selection inspects a row; consent still applies to the batch.
            }
        }, includeSelectionStates: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LongSelectedPathRemainsExactAndBothEndsReachable(bool permanent)
    {
        var ending = "\\" + HebrewPath[(RootPath.Length + 1)..];
        var prefix = RootPath + "\\" + new string('W', 118) + "\\";
        var commonLongPath = prefix + new string('M', 259 - prefix.Length - ending.Length) + ending;
        var path = permanent
            ? prefix + new string('M', 232) + "\\" + new string('W', 230) + ending
            : commonLongPath;
        if (permanent)
            Assert.InRange(path.Length, 260, 1024);
        else
            Assert.Equal(259, path.Length);

        return Inspect(permanent, [path], async (dialog, root, _) =>
        {
            var detail = dialog.Detail;
            AssertLiteral(detail, path, $"{Available}: {Recheck}");
            Assert.Equal(TextWrapping.Wrap, detail.TextWrapping);
            VisibleBounds(root, detail, new Rect(detail.RenderSize));
            detail.ScrollToHome();
            await Layout(root);
            Assert.Equal(0, detail.GetFirstVisibleLineIndex());
            var lastPathLine = detail.GetLineIndexFromCharacterIndex(path.Length - 1);
            Assert.True(lastPathLine > 0);
            detail.ScrollToLine(lastPathLine);
            await Layout(root);
            Assert.InRange(lastPathLine, detail.GetFirstVisibleLineIndex(), detail.GetLastVisibleLineIndex());
            detail.ScrollToHome();
            await Layout(root);
            Assert.Equal(0, detail.GetFirstVisibleLineIndex());

            if (OrderedPath(root) is { } ordered)
            {
                Assert.True(ordered.Focusable && ordered.IsTabStop);
                Assert.Equal("Ruta por componentes", AutomationProperties.GetName(ordered));
                Assert.True(ordered.ScrollableWidth > 0);
                var parts = OrderedTokens(ordered, PathTokens(path));
                var first = parts[0];
                var last = parts[^1];
                var lastBounds = new Rect(last.RenderSize);
                VisibleBounds(root, first, new Rect(first.RenderSize));
                var clip = VisualParents(last).OfType<ScrollContentPresenter>()
                    .First(presenter => ReferenceEquals(presenter.ScrollOwner, ordered));
                Assert.True(last.TransformToAncestor(clip).TransformBounds(lastBounds).Left >= clip.RenderSize.Width);
                ordered.ScrollToRightEnd();
                await Layout(root);
                Assert.Equal(ordered.ScrollableWidth, ordered.HorizontalOffset);
                VisibleBounds(root, last, lastBounds);
                ordered.ScrollToLeftEnd();
                await Layout(root);
                Assert.Equal(0d, ordered.HorizontalOffset);
                VisibleBounds(root, first, new Rect(first.RenderSize));
            }
        });
    }

    [Theory]
    [InlineData(false, "Mover a la Papelera")]
    [InlineData(true, "Eliminar permanentemente")]
    public Task KeepsMethodWarningsCancelDefaultAndActionGuard(bool permanent, string caption) =>
        Inspect(permanent, [HebrewPath], async (dialog, root, binding) =>
        {
            Assert.Equal(caption, dialog.Title);
            Assert.Equal(permanent ? Irreversible : "", dialog.Warning.Text);
            Assert.Equal(permanent ? Visibility.Visible : Visibility.Collapsed, dialog.Warning.Visibility);
            if (permanent)
                VisibleBounds(root, dialog.Warning, new Rect(dialog.Warning.RenderSize));

            Assert.Equal(2, Descendants(root).OfType<Button>().Count());
            var cancel = dialog.CancelButton;
            var action = dialog.ActionButton;
            Assert.Equal("CleanupConfirmationCancel", AutomationProperties.GetAutomationId(cancel));
            Assert.Equal("CleanupConfirmationAction", AutomationProperties.GetAutomationId(action));
            Assert.Equal("Cancelar", new ButtonAutomationPeer(cancel).GetName());
            Assert.Equal(caption, new ButtonAutomationPeer(action).GetName());
            Assert.Equal(caption, action.Content);
            Assert.Same(cancel, FocusManager.GetFocusedElement(dialog));
            Assert.True(cancel.IsDefault && cancel.IsCancel && cancel.IsEnabled && cancel.Focusable && cancel.IsTabStop);
            Assert.False(action.IsDefault);
            Assert.False(action.IsCancel);
            Assert.True(action.IsEnabled && action.Focusable && action.IsTabStop);
            VisibleBounds(root, cancel, new Rect(cancel.RenderSize));
            VisibleBounds(root, action, new Rect(action.RenderSize));

            var notice = Assert.Single(Descendants(root).OfType<TextBlock>(),
                text => AutomationProperties.GetAutomationId(text) == "CleanupConfirmationInvalidated");
            Assert.Equal(Visibility.Collapsed, notice.Visibility);
            binding.Invalidate();
            await Layout(root);
            Assert.False(action.IsEnabled);
            Assert.True(cancel.IsEnabled && cancel.IsCancel && cancel.IsDefault);
            Assert.Equal(Invalidated, notice.Text);
            Assert.Equal(Visibility.Visible, notice.Visibility);
            VisibleBounds(root, notice, new Rect(notice.RenderSize));
        });

    [Theory]
    [InlineData(false, "Mover a la Papelera")]
    [InlineData(true, "Eliminar permanentemente")]
    public Task ExpandedCompactClientKeepsLogicalKeyboardTargetsAndConsentGuards(bool permanent, string caption)
    {
        // Model the depth of the independent scan's scope without touching the filesystem.
        const string scopePath = RootPath + @"\private-run-desktop-parent-dac-vmr70"
            + @"\independent-case-0123456789abcdef0123456789abcdef\temp\selected";
        string[] paths = [scopePath + HebrewPath[RootPath.Length..], scopePath + SiblingPath[RootPath.Length..]];
        return Inspect(permanent, paths, async (dialog, root, binding) =>
        {
            var scope = Assert.Single(Descendants(root).OfType<Expander>());
            Assert.Equal("Carpetas verificadas", scope.Header);
            scope.IsExpanded = true;
            await Layout(root);
            Assert.True(scope.IsExpanded);
            Assert.Equal(scopePath, Assert.Single(dialog.Scope.Items.Cast<string>()));
            Assert.Equal(paths, dialog.Paths.Items.Cast<CleanupReviewEntry>().Select(entry => entry.FullPath));
            Assert.True(binding.CanConfirm && dialog.ActionButton.IsEnabled);
            Assert.Equal(permanent ? Irreversible : "", dialog.Warning.Text);
            Assert.Equal(permanent ? Visibility.Visible : Visibility.Collapsed, dialog.Warning.Visibility);

            var listBounds = CompactTabTarget(root, dialog.Paths);
            Assert.Equal(0, dialog.Paths.SelectedIndex);
            Assert.Equal(SelectionMode.Single, dialog.Paths.SelectionMode);
            Assert.True(VisibleRow(0).IsSelected);

            // These are logical tab targets and measured viewports, not real input or modal focus.
            Assert.Equal(KeyboardNavigationMode.Cycle, KeyboardNavigation.GetTabNavigation(dialog));
            // The expander header and the generated scope item are tab targets, not the list container.
            Assert.True(dialog.Scope.IsEnabled);
            CompactBounds(root, dialog.Scope);
            var scopeHeader = Assert.IsAssignableFrom<System.Windows.Controls.Primitives.ToggleButton>(
                scope.Template.FindName("HeaderSite", scope));
            CompactTabTarget(root, scopeHeader);
            Assert.Equal(KeyboardNavigationMode.Once, KeyboardNavigation.GetTabNavigation(dialog.Scope));
            var scopeRow = Assert.IsType<ListBoxItem>(dialog.Scope.ItemContainerGenerator.ContainerFromIndex(0));
            Assert.Equal(scopePath, Assert.IsType<string>(scopeRow.Content));
            Assert.True(scopeRow.IsEnabled && scopeRow.Focusable && scopeRow.IsTabStop);
            Assert.Equal(Visibility.Visible, scopeRow.Visibility);
            var scopeViewport = Assert.Single(VisualParents(scopeRow)
                .TakeWhile(parent => !ReferenceEquals(parent, dialog.Scope)).OfType<ScrollContentPresenter>());
            CompactBounds(root, scopeViewport);
            var viewportBounds = new Rect(scopeViewport.RenderSize);
            var scopeRowBounds = scopeRow.TransformToAncestor(scopeViewport).TransformBounds(new Rect(scopeRow.RenderSize));
            var height = viewportBounds.Height;
            var rounding = 4 * (Math.BitIncrement(height) - height);
            // The long scope path may scroll horizontally; the complete row height must still be visible.
            Assert.True(scopeRowBounds.Top >= -rounding && scopeRowBounds.Bottom <= viewportBounds.Bottom + rounding
                && Rect.Intersect(scopeRowBounds, viewportBounds).Width > 0 && scopeRowBounds.Height > 0,
                $"Scope row {scopeRowBounds} must fit vertically and be visible in {viewportBounds}.");
            var ordered = Assert.IsType<ScrollViewer>(OrderedPath(root));
            var orderedBounds = CompactTabTarget(root, ordered);
            var detailBounds = CompactTabTarget(root, dialog.Detail);
            Assert.True(listBounds.Top < orderedBounds.Top && orderedBounds.Top < detailBounds.Top);
            if (permanent)
                CompactBounds(root, dialog.Warning);

            var cancel = dialog.CancelButton;
            var action = dialog.ActionButton;
            Assert.Same(cancel, FocusManager.GetFocusedElement(dialog));
            Assert.Equal("Cancelar", new ButtonAutomationPeer(cancel).GetName());
            Assert.Equal(caption, new ButtonAutomationPeer(action).GetName());
            Assert.True(cancel.IsDefault && cancel.IsCancel);
            Assert.False(action.IsDefault || action.IsCancel);
            CompactTabTarget(root, cancel);
            CompactTabTarget(root, action);

            var notice = Assert.Single(Descendants(root).OfType<TextBlock>(),
                text => AutomationProperties.GetAutomationId(text) == "CleanupConfirmationInvalidated");
            Assert.Equal(Visibility.Collapsed, notice.Visibility);
            await SelectVisibleRowAndCheckDetail(1);
            Assert.True(binding.CanConfirm && action.IsEnabled);

            binding.Invalidate();
            await Layout(root);
            Assert.False(binding.CanConfirm || action.IsEnabled);
            Assert.True(scope.IsExpanded);
            Assert.Equal(Invalidated, notice.Text);
            CompactBounds(root, notice);
            if (permanent)
                CompactBounds(root, dialog.Warning);
            CompactTabTarget(root, cancel);
            CompactBounds(root, action);
            Assert.True(cancel.IsDefault && cancel.IsCancel);
            await SelectVisibleRowAndCheckDetail(0);
            Assert.False(binding.CanConfirm || action.IsEnabled);

            ListBoxItem VisibleRow(int index)
            {
                var row = Assert.IsType<ListBoxItem>(dialog.Paths.ItemContainerGenerator.ContainerFromIndex(index));
                Assert.True(row.Focusable && row.IsEnabled);
                CompactBounds(root, row); // The entire row must fit inside the list's scroll viewport as well.
                return row;
            }

            async Task SelectVisibleRowAndCheckDetail(int index)
            {
                var entry = binding.Review.Entries[index];
                dialog.Paths.ScrollIntoView(entry);
                await Layout(root);
                VisibleRow(index).IsSelected = true;
                await Layout(root);
                Assert.Same(entry, dialog.Paths.SelectedItem);
                Assert.True(VisibleRow(index).IsSelected);
                var path = paths[index];
                var tokens = PathTokens(path);
                var components = OrderedTokens(ordered, tokens);
                AssertTokensPrecede(tokens, components.Select(part =>
                    part.TransformToAncestor(ordered).TransformBounds(new Rect(part.RenderSize))).ToArray());
                Assert.Equal(0d, ordered.HorizontalOffset);
                CompactBounds(root, components[0]);
                ordered.ScrollToRightEnd();
                await Layout(root);
                CompactBounds(root, components[^1]);
                AssertLiteral(dialog.Detail, path, $"{Available}: {Recheck}");
            }
        }, effectiveRoot: scopePath);
    }

    private static Rect CompactTabTarget(FrameworkElement root, Control control)
    {
        Assert.True(control.Focusable && control.IsTabStop && control.IsEnabled);
        return CompactBounds(root, control);
    }

    private static Rect CompactBounds(FrameworkElement root, FrameworkElement element)
    {
        Assert.Equal(Visibility.Visible, element.Visibility);
        Assert.True(element.RenderSize.Width > 0 && element.RenderSize.Height > 0,
            $"{element.Name} has no arranged area in the compact client.");
        var bounds = VisibleBounds(root, element, new Rect(element.RenderSize));
        var margin = root.Margin;
        var inner = new Rect(new Size(Math.Min(root.RenderSize.Width, Client.Width - margin.Left - margin.Right),
            Math.Min(root.RenderSize.Height, Client.Height - margin.Top - margin.Bottom)));
        var scale = Math.Max(inner.Width, inner.Height);
        var rounding = 4 * (Math.BitIncrement(scale) - scale);
        inner.Inflate(rounding, rounding);
        Assert.True(inner.Contains(bounds), $"{element.Name} bounds {bounds} must fit in the compact client {inner}.");
        return bounds;
    }

    private static Task Inspect(bool permanent, string[] paths,
        Func<CleanupConfirmationDialog, FrameworkElement, CleanupReviewBinding, Task> inspect,
        bool includeSelectionStates = false, string effectiveRoot = RootPath) => InspectionPathReviewTests.OnSta(async () =>
    {
        // This constructor only checks DOS syntax using the scanner's parser; there is no filesystem probe.
        _ = new ScanProtectionContext(effectiveRoot, paths);
        var entries = paths.Select((path, index) =>
        {
            var refusal = includeSelectionStates && index == 2 ? SkipReason.ProtectedPath : (SkipReason?)null;
            var item = SyntheticItem(path, index, refusal);
            var recycleRefusal = path.Length > 259 ? SkipReason.AmbiguousPath : refusal;
            Assert.Equal(recycleRefusal, WindowsScanner.RecycleReviewRefusal(item));
            return new CleanupReviewEntry(item, Hidden: includeSelectionStates && index == 1,
                Refusal: refusal is null ? null : Refusal);
        }).ToArray();
        var configuration = new CatalogSnapshot(DetectionCatalog.Factory, CatalogSource.FactoryDefaults,
            @"D:\fixture-preferences", default);
        // The unshown dialog consumes review display data only; no scan plan or execution port exists here.
        var review = new CleanupReview(permanent ? CleanupAction.PermanentDelete : CleanupAction.Recycle,
            null!, CleanMode.General, [effectiveRoot], ScanSettings.Default, configuration, 1, [.. entries]);
        var binding = new CleanupReviewBinding(review);
        var dialog = new CleanupConfirmationDialog(binding);
        try
        {
            var root = Assert.IsAssignableFrom<FrameworkElement>(dialog.Content);
            await Layout(root);
            await inspect(dialog, root, binding);
            Assert.Same(binding, dialog.DataContext);
            Assert.Same(review, binding.Review);
            Assert.False(dialog.IsVisible);
            Assert.Null(dialog.DialogResult);
        }
        finally { dialog.Close(); }
    });

    // Construct only the synthetic scanner output, as in InspectionSortIndicatorTests.
    private static CleanItem SyntheticItem(string path, int index, SkipReason? refusal)
    {
        var constructor = Assert.Single(typeof(CleanItem).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic));
        return (CleanItem)constructor.Invoke([path, ScanCatalog.Factory.General, CandidateKind.StaleUserTemporaryFile,
            new FileIdentity(new Guid(1, 0, 0, new byte[8]), 37, new Guid(index + 1, 0, 0, new byte[8])),
            1L, DateTimeOffset.UnixEpoch, $"fixture-{index}", refusal, false]);
    }

    private static async Task Layout(FrameworkElement root)
    {
        root.Measure(Client.Size);
        root.Arrange(Client);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        root.UpdateLayout();
    }

    private static void AssertLiteral(TextBox detail, string path, string status, string? hidden = null)
    {
        Assert.True(detail.IsReadOnly && detail.Focusable && detail.IsTabStop);
        var peer = new TextBoxAutomationPeer(detail);
        Assert.Equal("Ruta completa, disponibilidad y motivo", peer.GetName());
        var value = Assert.IsAssignableFrom<IValueProvider>(peer.GetPattern(PatternInterface.Value));
        var text = Assert.IsAssignableFrom<ITextProvider>(peer.GetPattern(PatternInterface.Text));
        Assert.True(value.IsReadOnly);
        string[] lines = hidden is null ? [path, status] : [path, status, hidden];
        foreach (var literal in new[] { detail.Text, value.Value, text.DocumentRange.GetText(-1) })
            Assert.Equal(lines, literal.Split(["\r\n", "\n"], StringSplitOptions.None));
        detail.Select(0, path.Length);
        Assert.Equal(path, detail.SelectedText);
        Assert.Equal(path, Assert.Single(text.GetSelection()).GetText(-1));
    }

    private static ScrollViewer? OrderedPath(FrameworkElement root) => Descendants(root).OfType<ScrollViewer>()
        .SingleOrDefault(viewer => AutomationProperties.GetAutomationId(viewer) == OrderedPathId);

    private static string[] PathTokens(string path) => path.Split('\\').SelectMany((part, index) =>
        index == 0 ? new[] { part } : new[] { "\\", part }).ToArray();

    private static TextBlock[] OrderedTokens(ScrollViewer ordered, string[] tokens)
    {
        var parts = Descendants(ordered).OfType<TextBlock>().ToArray();
        Assert.Equal(tokens, parts.Select(part => part.Text));
        return parts;
    }

    // MR67's character-edge oracle lets the original dialog fail on geometry, not on a missing new element.
    private static Rect RawBounds(FrameworkElement root, TextBox detail, int start, int count)
    {
        Rect bounds = Rect.Empty;
        for (var index = start; index < start + count; index++)
        {
            var leading = detail.GetRectFromCharacterIndex(index, false);
            var trailing = detail.GetRectFromCharacterIndex(index, true);
            Assert.False(leading.IsEmpty || trailing.IsEmpty, $"No character geometry for {index} in {detail.Text}.");
            bounds.Union(leading);
            bounds.Union(trailing);
        }
        Assert.True(new Rect(detail.RenderSize).Contains(bounds));
        return VisibleBounds(root, detail, bounds);
    }

    private static void AssertTokensPrecede(string[] tokens, Rect[] bounds)
    {
        for (var index = 1; index < bounds.Length; index++)
            AssertPrecedes(tokens[index - 1], bounds[index - 1], tokens[index], bounds[index]);
    }

    private static void AssertPrecedes(string before, Rect left, string after, Rect right)
    {
        var scale = Math.Max(left.Right, right.Right);
        var rounding = 4 * (Math.BitIncrement(scale) - scale);
        Assert.True(left.Top < right.Bottom && right.Top < left.Bottom &&
            left.Left + left.Width / 2 < right.Left + right.Width / 2 && left.Right - right.Left <= rounding,
            $"Expected {before} left of {after} on the same row: {left} vs. {right}");
    }

    private static Rect VisibleBounds(FrameworkElement root, FrameworkElement element, Rect local)
    {
        Assert.True(local.Width > 0 && local.Height > 0);
        var bounds = element.TransformToAncestor(root).TransformBounds(local);
        Assert.True(Client.Contains(bounds), $"{bounds} must fit in {Client}.");
        foreach (var clip in VisualParents(element).OfType<ScrollContentPresenter>())
        {
            var placed = element.TransformToAncestor(clip).TransformBounds(local);
            var visible = new Rect(clip.RenderSize);
            var scale = Math.Max(clip.ExtentWidth, clip.ExtentHeight);
            var rounding = 4 * (Math.BitIncrement(scale) - scale);
            visible.Inflate(rounding, rounding);
            Assert.True(visible.Contains(placed), $"{placed} must fit in the scroll viewport {visible}.");
        }
        return bounds;
    }

    private static IEnumerable<DependencyObject> VisualParents(DependencyObject child)
    {
        for (var parent = VisualTreeHelper.GetParent(child); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            yield return parent;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root) =>
        LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>()
            .SelectMany(child => Descendants(child).Prepend(child));
}
