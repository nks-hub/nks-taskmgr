using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    /// <summary>Checks what the Applications table shows for synthetic groups: rows, totals, members, header sorting, selection and search.</summary>
    private async Task CheckApplicationTableAsync()
    {
        var alpha = TableProcess(910000, 0, "Table Alpha", 5, 40);
        var alphaOne = TableProcess(910001, 910000, "Table Alpha Child 1", 10, 30);
        var alphaTwo = TableProcess(910002, 910000, "Table Alpha Child 2", 15, 20);
        var beta = TableProcess(910100, 0, "Table Beta", 50, 10);
        var gamma = TableProcess(910200, 0, "Table Gamma", 1, 200);
        var gammaOne = TableProcess(910201, 910200, "Table Gamma Child", 1, 100);
        ProcessRow[] rows = [alpha, alphaOne, alphaTwo, beta, gamma, gammaOne];
        var applications = new[] { alpha, beta, gamma }.Select(row => NavigationApplication(row, row.Name)).ToArray();
        await WithApplicationFixtureAsync(rows, applications, async () => {
            CancelNavigationRestore(); processNavigation = applicationNavigation = null; pendingApplicationSelection = null;
            appSortColumn = 0; appSortDescending = false; expandedApps.Clear();
            model.RestoreProcessNavigation(ProcessMode.All, "", 0, false, null, []);
            processQuery = ""; ShowView(DesktopView.Processes); RefreshProcesses();
            await SetNavigationQueryAsync("");
            new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(applicationNav).Invoke();
            await NavigationRenderedAsync();
            TableRequire(view == DesktopView.Applications && appsPane.Visibility == Visibility.Visible,
                $"The Applications view did not show its table: view={view};appsPane={appsPane.Visibility}");

            // Collapsed: one row per application with the totals over all its processes.
            RequireApplicationGroups([alpha.Key, beta.Key, gamma.Key], "name ascending");
            TableRequire(appItems.Count == 3, "Collapsed groups listed their members: " + DescribeTable());
            CheckGroupLine([alpha, alphaOne, alphaTwo], "Table Alpha");
            CheckGroupLine([beta], "Table Beta");
            CheckGroupLine([gamma, gammaOne], "Table Gamma");
            CheckRenderedLines("collapsed");

            // Expanded: the members follow their group, parent first, with their own values.
            ToggleAppGroup(appGroupItems[alpha.Key]); await NavigationRenderedAsync();
            RequireTableLines(["group:910000", "process:910000", "process:910001", "process:910002", "group:910100", "group:910200"], "Alpha expanded");
            var rootLine = appProcessItems[alpha.Key];
            TableRequire(rootLine.Cpu == alpha.CpuText && appProcessItems[alphaOne.Key].Depth == rootLine.Depth + 1 && appProcessItems[alphaOne.Key].Cpu == alphaOne.CpuText,
                $"A member line does not show its own values: root={rootLine.Cpu}/{rootLine.Depth};child={appProcessItems[alphaOne.Key].Cpu}/{appProcessItems[alphaOne.Key].Depth}");
            CheckRenderedLines("expanded");
            ToggleAppGroup(appGroupItems[alpha.Key]); await NavigationRenderedAsync();
            TableRequire(appItems.Count == 3, "Collapsing a group left its members in the table: " + DescribeTable());

            // Sorting through the real header buttons; numbers start with the largest.
            await SortAndCheckAsync(0, true, [gamma.Key, beta.Key, alpha.Key], "name descending");
            await SortAndCheckAsync(2, true, [beta.Key, alpha.Key, gamma.Key], "CPU descending");
            await SortAndCheckAsync(2, false, [gamma.Key, alpha.Key, beta.Key], "CPU ascending");
            await SortAndCheckAsync(3, true, [gamma.Key, alpha.Key, beta.Key], "memory descending");
            await SortAndCheckAsync(0, false, [alpha.Key, beta.Key, gamma.Key], "name ascending");

            // Selecting a member line selects its application and process, and the selection survives a re-sort.
            ToggleAppGroup(appGroupItems[gamma.Key]); await NavigationRenderedAsync();
            var line = appProcessItems.GetValueOrDefault(gammaOne.Key);
            TableRequire(line is not null && appItems.Contains(line), "The expanded Gamma group does not list its member: " + DescribeTable());
            appsList.SelectedItem = line; RefreshProcesses(); await NavigationRenderedAsync();
            TableRequire(model.Applications.Selected?.Key == gamma.Key && SelectedProcess?.Key == gammaOne.Key && ReferenceEquals(appsList.SelectedItem, line),
                $"Selecting a member line did not select its application and process: group={model.Applications.Selected?.Key.Pid};process={SelectedProcess?.Key.Pid};selected={(appsList.SelectedItem as GroupLine)?.Title}");
            await SortAndCheckAsync(3, true, [gamma.Key, alpha.Key, beta.Key], "memory descending with selection");
            await SortAndCheckAsync(2, true, [beta.Key, alpha.Key, gamma.Key], "CPU descending with selection");
            TableRequire(ReferenceEquals(appsList.SelectedItem, line) && SelectedProcess?.Key == gammaOne.Key && model.Applications.Selected?.Key == gamma.Key,
                $"Sorting lost the selected member line: group={model.Applications.Selected?.Key.Pid};process={SelectedProcess?.Key.Pid};selected={(appsList.SelectedItem as GroupLine)?.Title}");
            CheckRenderedLines("selected after sorting");

            // The search box filters the applications and also finds one by the PID of a member.
            await SetNavigationQueryAsync("Gamma");
            RequireApplicationGroups([gamma.Key], "search by name");
            await SetNavigationQueryAsync("910001");
            RequireApplicationGroups([alpha.Key], "search by member PID");
            await SetNavigationQueryAsync("no such application");
            RequireApplicationGroups([], "search without a match");
            await SetNavigationQueryAsync("");
            RequireApplicationGroups([beta.Key, alpha.Key, gamma.Key], "search cleared");
            App.Trace("Application table passed: group rows and totals; members with own values; header sort by name, CPU and memory; member selection kept by sorting; search by name and member PID");
        });
    }

    private const ulong Mebi = 1048576;

    private static void TableRequire(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private static ProcessRow TableProcess(uint pid, uint parent, string name, double cpu, ulong mebibytes)
        => NavigationProcess(pid, parent, name, 0, cpu, mebibytes * Mebi);

    private string DescribeTable() => string.Join("|", appItems.Select(line => LineId(line) + "=" + line.Title));

    private void RequireTableLines(string[] expected, string stage)
    {
        var actual = appItems.Select(LineId).ToArray();
        TableRequire(actual.SequenceEqual(expected), $"The application table lists other lines ({stage}): expected {string.Join(",", expected)}; actual {string.Join(",", actual)}");
    }

    /// <summary>The group row shows the application name, its process count and the sums of CPU and working set over the members.</summary>
    private void CheckGroupLine(ProcessRow[] members, string name)
    {
        var line = appGroupItems.GetValueOrDefault(members[0].Key);
        string cpu = Display.Number(members.Sum(row => row.Cpu.Value), " %"), memory = Display.Bytes((ulong)members.Sum(row => (double)row.WorkingBytes));
        TableRequire(line is { IsGroup: true } && line.Title.StartsWith(name + " (" + members.Length + ")", StringComparison.Ordinal) && line.Cpu == cpu && line.Memory == memory,
            $"The application group {name} shows other totals: expected {name} ({members.Length}) / {cpu} / {memory}; actual {line?.Title} / {line?.Cpu} / {line?.Memory}");
    }

    private async Task SortAndCheckAsync(int column, bool descending, ProcessKey[] order, string stage)
    {
        await SortApplicationTableAsync(column);
        TableRequire(appSortColumn == column && appSortDescending == descending,
            $"The header click set another sort ({stage}): column={appSortColumn};descending={appSortDescending}");
        RequireApplicationGroups(order, stage);
        string[] names = [Loc.T("Aplikace"), "", "CPU", Loc.T("Paměť")];
        string caption = names[column] + (descending ? " ↓" : " ↑");
        TableRequire(appHeaders[column].Text.Text.EndsWith(descending ? " ↓" : " ↑", StringComparison.Ordinal)
            && appHeaders.Count(header => header.Text.Text.EndsWith("↓", StringComparison.Ordinal) || header.Text.Text.EndsWith("↑", StringComparison.Ordinal)) == 1,
            $"The sorted header does not show the only arrow ({stage}): wanted {caption}; actual {string.Join("|", appHeaders.Select(header => header.Text.Text))}");
        CheckRenderedLines(stage);
    }

    /// <summary>Every realized row of the table must show its title and CPU text in real, laid-out text blocks.</summary>
    private void CheckRenderedLines(string stage)
    {
        appsList.UpdateLayout();
        int checkedRows = 0;
        foreach (var line in appItems) {
            if (appsList.ContainerFromItem(line) is not ListViewItem { IsLoaded: true } container) continue;
            var text = TextBlocksOf(container).Where(block => block.Visibility == Visibility.Visible && block.ActualWidth > 0 && block.ActualHeight > 0).Select(block => block.Text).ToArray();
            TableRequire(text.Contains(line.Title) && text.Contains(line.Cpu),
                $"A realized application row shows other text ({stage}): expected {line.Title} / {line.Cpu}; actual {string.Join("|", text)}");
            ++checkedRows;
        }
        TableRequire(checkedRows > 0, $"The application table rendered no row ({stage}): lines={appItems.Count};listHeight={appsList.ActualHeight}");
    }

    private static IEnumerable<TextBlock> TextBlocksOf(DependencyObject root)
    {
        if (root is TextBlock text) yield return text;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); ++i)
            foreach (var child in TextBlocksOf(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
}
