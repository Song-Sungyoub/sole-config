using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Runtime.InteropServices;

namespace ConfigEditor;

public partial class MainWindow
{
    [StructLayout(LayoutKind.Sequential)] private struct ScreenPoint { public int X; public int Y; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out ScreenPoint point);
    private Point tabDragStart;
    private FileSession? draggedTab;
    private bool tabDragCancelled;
    private static int activeTabDrags;
    private TabDragPreview? tabDragPreview;
    private bool deferTransferredTabLoad,tabContentPending;
    private int tabLoadGeneration;
    private (FileSession Session,ConfigDocument Document)? incomingTabDocument;
    private Border? tabLoadingOverlay;
    private static readonly SemaphoreSlim openGate = new(1, 1);
    internal static IEnumerable<MainWindow> Editors => Application.Current.Windows.OfType<MainWindow>();
    internal void BringForward()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }
    private void TabMouseDown(object sender, MouseButtonEventArgs e)
    {
        if(ReferenceEditor!=null)return;
        draggedTab = Find<Button>(e.OriginalSource as DependencyObject) == null
            ? Find<TabItem>(e.OriginalSource as DependencyObject)?.DataContext as FileSession : null;
        tabDragStart = e.GetPosition(Files);
        if (draggedTab != null && MarkTabs(draggedTab)) { draggedTab = null; e.Handled = true; return; }
        // Do not select/parse a different large file just to start dragging its header.
        if (draggedTab != null) { Files.CaptureMouse();e.Handled=true; }
    }
    // Ctrl+click toggles a tab, Shift+click marks the range from the active tab. The active tab joins the group.
    private bool MarkTabs(FileSession tab)
    {
        var mods = Keyboard.Modifiers;
        if (mods.HasFlag(ModifierKeys.Shift) && Session is { } active)
        {
            int a = sessions.IndexOf(active), b = sessions.IndexOf(tab);
            for (int i = 0; i < sessions.Count; i++) sessions[i].Marked = i >= Math.Min(a, b) && i <= Math.Max(a, b);
            return true;
        }
        if (mods.HasFlag(ModifierKeys.Control)) { tab.Marked = !tab.Marked; if (Session != null) Session.Marked = sessions.Any(s => s != Session && s.Marked); return true; }
        return false;
    }
    private FileSession[] TabGroup(FileSession tab) => tab.Marked ? sessions.Where(s => s.Marked).ToArray() : [tab];
    private static void ClearMarks(IEnumerable<FileSession> tabs) { foreach (var t in tabs) t.Marked = false; }
    private void TabMouseUp(object sender, MouseButtonEventArgs e)
    {
        var tab=draggedTab;draggedTab=null;Files.ReleaseMouseCapture();
        if(tab!=null&&sessions.Contains(tab)){if(!tab.Marked)ClearMarks(sessions);Files.SelectedItem=tab;e.Handled=true;}
    }
    private void TabMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || draggedTab == null) return;
        var point = e.GetPosition(Files);
        if (Math.Abs(point.X - tabDragStart.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(point.Y - tabDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var tab = draggedTab; draggedTab = null; tabDragCancelled = false;
        Files.ReleaseMouseCapture();
        var group = TabGroup(tab);
        var data = new DataObject(); data.SetData(typeof(FileSession), tab); data.SetData(typeof(FileSession[]), group);
        activeTabDrags++;
        try
        {
            tabDragPreview=new TabDragPreview(group.Length>1?$"{group.Length}개 탭":tab.Title,group.Length>1?"여러 문서":tab.Format);
            UpdateTabDragPreview();
            var effect = DragDrop.DoDragDrop(Files, data, DragDropEffects.Move);
            FinishTabDrag(group, effect);
        }
        finally { tabDragPreview?.Close();tabDragPreview=null;activeTabDrags--; }
    }
    private void UpdateTabDragPreview()
    {
        if(tabDragPreview==null||!GetCursorPos(out var point))return;
        bool overTabs=Editors.Any(w=>IsOverTabStrip(w,new Point(point.X,point.Y)));
        if(overTabs){tabDragPreview.Hide();return;}
        if(!tabDragPreview.IsVisible)tabDragPreview.Show();
        tabDragPreview.Follow(point.X,point.Y);
    }
    private static bool IsOverTabStrip(MainWindow window,Point screen)
    {
        if(!window.IsVisible||window.WindowState==WindowState.Minimized||!window.Files.IsVisible||PresentationSource.FromVisual(window.Files)==null)return false;
        return new Rect(window.Files.RenderSize).Contains(window.Files.PointFromScreen(screen));
    }
    private void FinishTabDrag(FileSession[] group, DragDropEffects effect)
    {
        var tab = group[0];
        // A successful merge can close this window inside the OLE drag loop.
        if (effect != DragDropEffects.None || tabDragCancelled || ReferenceEditor!=null || !sessions.Contains(tab) || PresentationSource.FromVisual(Files) == null) return;
        // WPF's cached mouse position can still point to the tab after the OLE drag loop returns.
        if(!GetCursorPos(out var screen))return;
        var point=new Point(screen.X,screen.Y);
        // A busy destination may reject a drop. Do not turn that rejection into a new window.
        if(!Editors.Any(w=>IsOverTabStrip(w,point)))DetachTabs(group,point);
    }
    private void TabDragContinue(object sender, QueryContinueDragEventArgs e)
    {
        if (e.EscapePressed || (e.KeyStates & DragDropKeyStates.RightMouseButton) != 0) {tabDragCancelled = true;tabDragPreview?.Hide();}
        else UpdateTabDragPreview();
    }
    private void TabDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(FileSession))) return;
        e.Effects = DragDropEffects.Move; e.Handled = true;
    }
    private void OutsideTabDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(typeof(FileSession)) && !new Rect(Files.RenderSize).Contains(e.GetPosition(Files)))
        {
            e.Effects = DragDropEffects.None; e.Handled = true;
        }
    }
    private void TabDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(FileSession)) is not FileSession tab) return;
        var group = e.Data.GetData(typeof(FileSession[])) as FileSession[] ?? [tab];
        var before = Find<TabItem>(e.OriginalSource as DependencyObject)?.DataContext as FileSession;
        var index = before == null ? sessions.Count : sessions.IndexOf(before);
        if (before != null && Find<TabItem>(e.OriginalSource as DependencyObject) is { } item && e.GetPosition(item).X > item.ActualWidth / 2) index++;
        // Dropping on a tab of the moving group keeps the group where it is.
        if (before != null && group.Contains(before) && group.Length > 1) { e.Effects = DragDropEffects.Move; e.Handled = true; return; }
        e.Effects = MoveTabsHere(group, index)?DragDropEffects.Move:DragDropEffects.None; e.Handled = true;
    }
    private bool MoveTabHere(FileSession tab, int index)
    {
        var owner = Editors.FirstOrDefault(w => w.sessions.Contains(tab));
        if (owner == null || owner.ReferenceEditor!=null || ReferenceEditor!=null) return false;
        if (owner == this)
        {
            var old = sessions.IndexOf(tab); if (index > old) index--;
            sessions.Move(old, Math.Clamp(index, 0, sessions.Count - 1)); Files.SelectedItem = tab; return true;
        }
        // Move the original session so unsaved text, disk fingerprint, encoding and history stay intact.
        if (owner.Session == tab&&!owner.tabContentPending) { owner.CaptureCellInput();tab.SearchText = owner.Search.Text; tab.SourceMode = owner.sourceMode; }
        if(owner.Session==tab&&owner.document is {} parsed&&parsed.Text==tab.Text&&parsed.Format==tab.Format&&parsed.Separator==tab.Separator)incomingTabDocument=(tab,parsed);
        deferTransferredTabLoad=owner.deferTransferredTabLoad=true;
        try
        {
            sessions.Insert(Math.Clamp(index, 0, sessions.Count), tab); Files.SelectedItem = tab;
            owner.sessions.Remove(tab);
        }
        finally { deferTransferredTabLoad=owner.deferTransferredTabLoad=false; }
        if (owner.sessions.Count == 0)
        {
            try { Checkpoint(); }catch(Exception ex){Message.Text="탭은 이동했지만 복원본을 저장하지 못했습니다: "+ex.Message;workspacePending=true;return true;}
            if (Application.Current.MainWindow == owner) Application.Current.MainWindow = this;
            owner.Close();
        }
        BringForward();
        return true;
    }
    // Moves the tabs in order; index advances past each inserted tab. Marks are cleared after a move.
    private bool MoveTabsHere(FileSession[] group, int index)
    {
        bool moved = false;
        foreach (var tab in group)
        {
            if (!MoveTabHere(tab, index)) break;
            moved = true; index = sessions.IndexOf(tab) + 1;
        }
        ClearMarks(group);
        if (moved) Files.SelectedItem = group.LastOrDefault(sessions.Contains);
        return moved;
    }
    private void DetachTab(FileSession tab,Point? screenPoint=null)=>DetachTabs([tab],screenPoint);
    private void DetachTabs(FileSession[] group,Point? screenPoint=null)
    {
        var tab=group[0];
        if(!sessions.Contains(tab)||ReferenceEditor!=null)return;
        var target = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = Left + 32, Top = Top + 32 };
        target.editorView = editorView;target.stageWidths.AddRange(stageWidths);target.SetZoom(zoomPercent);target.Show();
        if(screenPoint is {} point)TabDragPreview.Place(target,(int)point.X-40,(int)point.Y-20);
        if(!target.MoveTabsHere(group,0)){target.closingForUpdate=true;target.Close();}
    }
    private void ShowTabLoading(FileSession tab)
    {
        tabLoadingOverlay??=new Border{Child=new TextBlock{HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,FontSize=16,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(24)}};
        ((TextBlock)tabLoadingOverlay.Child).Text=tab.Title+"\n문서를 여는 중…";
        tabLoadingOverlay.SetResourceReference(Border.BackgroundProperty,"Surface");tabLoadingOverlay.SetResourceReference(ForegroundProperty,"Text");
        Panel.SetZIndex(tabLoadingOverlay,20);if(!EditorArea.Children.Contains(tabLoadingOverlay))EditorArea.Children.Add(tabLoadingOverlay);
        EditorArea.Visibility=Visibility.Visible;EmptyState.Visibility=Visibility.Collapsed;EditorArea.IsEnabled=false;
    }
    private void HideTabLoading()
    {
        if(tabLoadingOverlay!=null)EditorArea.Children.Remove(tabLoadingOverlay);
        EditorArea.IsEnabled=true;tabContentPending=false;
    }
    private void TabContextMenu(object sender, MouseButtonEventArgs e)
    {
        if (Find<TabItem>(e.OriginalSource as DependencyObject)?.DataContext is not FileSession tab) return;
        var group = TabGroup(tab);
        if (group.Length == 1) { ClearMarks(sessions); Files.SelectedItem = tab; }
        var suffix = group.Length > 1 ? $" ({group.Length}개 탭)" : "";
        var menu = new ContextMenu(); var detach = new MenuItem { Header = "새 창으로 이동" + suffix };
        detach.Click += (_, _) => DetachTabs(group); menu.Items.Add(detach);
        foreach (var window in Editors.Where(w => w != this).ToArray())
        {
            var move = new MenuItem { Header = "다른 창으로 이동" + suffix + " · " + (window.Session?.Title ?? "빈 창") };
            move.Click += (_, _) => window.MoveTabsHere(group, window.sessions.Count); menu.Items.Add(move);
        }
        if(tab.FilePath is string path)
        {
            menu.Items.Add(new Separator());
            var copy=new MenuItem{Header="파일 경로 복사"};copy.Click+=(_,_)=>{try{Clipboard.SetText(path);}catch(Exception ex){Error(ex);}};menu.Items.Add(copy);
            var folder=new MenuItem{Header="파일 위치 열기"};folder.Click+=(_,_)=>{try{var start=new System.Diagnostics.ProcessStartInfo("explorer.exe"){UseShellExecute=true};start.Arguments="/select,\\\""+path+"\\\"";System.Diagnostics.Process.Start(start);}catch(Exception ex){Error(ex);}};menu.Items.Add(folder);
        }
        menu.Items.Add(new Separator());
        var closeAll = new MenuItem { Header = "모든 탭 닫기" };
        closeAll.Click += (_, _) => CloseAllTabs();
        menu.Items.Add(closeAll);
        menu.PlacementTarget = Files; menu.IsOpen = true; e.Handled = true;
    }
    private bool CloseAllTabs(Func<FileSession, bool>? confirm = null)
    {
        if (ReferenceEditor != null) { ReferenceEditor.Activate(); return false; }
        if (inlineBox != null && !CommitInline()) return false;
        CaptureCellInput();
        var tabs = sessions.ToArray();
        // Confirm every tab first, so Cancel leaves all tabs open.
        foreach (var tab in tabs) if (!(confirm ?? MayClose)(tab)) return false;
        foreach (var tab in tabs) sessions.Remove(tab);
        try { Checkpoint(); } catch (Exception ex) { Error(ex); }
        return true;
    }
    private async Task TestWindowTabs(string output)
    {
        var file = System.IO.Path.Combine(output, "tab-open.json");
        System.IO.File.WriteAllText(file, "{\"host\":\"original\"}");
        var count = sessions.Count;
        await Task.WhenAll(OpenPathAsync(file), OpenPathAsync(file));
        if (sessions.Count != count + 1) throw new Exception("Duplicate concurrent open");
        var tab = Session!;tab.Change("{\"host\":\"unsaved\"}");await ShowSessionText();
        SelectNode(document!.All.First(n=>n.Name=="host"),false);Search.Text="host";sourceMode=true;SetView();
        var path=tab.SelectedPath;
        DetachTab(tab);
        var target=Editors.Single(w=>w!=this&&w.sessions.Contains(tab));await target.WaitForTabLoad();
        if(sessions.Contains(tab)||target.Session!=tab||!tab.Dirty||!tab.CanUndo||target.Search.Text!="host"||!target.sourceMode||tab.SelectedPath!=path)throw new Exception("Tab detach state");
        await OpenPathAsync(file);
        if(sessions.Count!=count||target.sessions.Count!=1)throw new Exception("Duplicate open across windows");
        MoveTabHere(tab,0);await WaitForTabLoad();
        if(PresentationSource.FromVisual(target.Files)!=null)throw new Exception("Merged source window still connected");
        target.FinishTabDrag([tab],DragDropEffects.Move);
        target.FinishTabDrag([tab],DragDropEffects.None);
        if(Editors.Contains(target)||sessions[0]!=tab||Session!=tab||!tab.CanUndo||Search.Text!="host"||!sourceMode)throw new Exception("Tab merge and last-window close");
        MoveTabHere(tab,sessions.Count);
        if(sessions[^1]!=tab)throw new Exception("Tab reorder");
        tab.Undo();if(tab.Text!="{\"host\":\"original\"}")throw new Exception("Undo after tab transfer");
        await ShowSessionText();
        // Several marked tabs move together, keep their order, and come back in one move.
        var a=new FileSession("JSON","{}");var b=new FileSession("YAML","a: 1\n");sessions.Add(a);sessions.Add(b);
        Files.SelectedItem=a;a.Marked=b.Marked=true;var group=TabGroup(b);
        if(!group.SequenceEqual(new[]{a,b}))throw new Exception("Tab group order");
        DetachTabs(group);var many=Editors.Single(w=>w!=this&&w.sessions.Contains(a));await many.WaitForTabLoad();
        if(sessions.Contains(a)||sessions.Contains(b)||!many.sessions.SequenceEqual(new[]{a,b})||a.Marked||b.Marked)throw new Exception("Multi-tab detach");
        a.Marked=b.Marked=true;MoveTabsHere(many.TabGroup(a),0);await WaitForTabLoad();
        if(Editors.Contains(many)||sessions[0]!=a||sessions[1]!=b)throw new Exception("Multi-tab merge");
        sessions.Remove(a);sessions.Remove(b);
        var beforeClose = sessions.ToArray();
        if (CloseAllTabs(_ => false) || !sessions.SequenceEqual(beforeClose)) throw new Exception("Close all cancel preserves tabs");
        var confirmed = new List<FileSession>();
        if (!CloseAllTabs(s => { confirmed.Add(s); return true; }) || sessions.Count != 0 || !confirmed.SequenceEqual(beforeClose)) throw new Exception("Close all confirms and removes current window tabs");
        if (!CloseAllTabs(_ => throw new Exception("Empty window confirmation"))) throw new Exception("Close all empty window");
    }
}
