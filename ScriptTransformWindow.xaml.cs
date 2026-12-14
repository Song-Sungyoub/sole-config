using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace ConfigEditor;
public partial class ScriptTransformWindow : Window
{
    internal ScriptTransformViewModel Model {get;}
    private bool allowClose,closing;
    public ScriptTransformWindow(Window owner,ScriptTransformViewModel model,bool right)
    {
        InitializeComponent();SetResourceReference(StyleProperty,typeof(Window));Owner=owner;FontFamily=owner.FontFamily;Model=model;DataContext=model;
        CloseButton.HorizontalAlignment=right?HorizontalAlignment.Right:HorizontalAlignment.Left;
        TitleText.HorizontalAlignment=right?HorizontalAlignment.Left:HorizontalAlignment.Right;
        Width=Math.Min(1100,SystemParameters.WorkArea.Width-30);Height=Math.Min(780,SystemParameters.WorkArea.Height-30);
        MinWidth=Math.Min(760,Width);MinHeight=Math.Min(560,Height);
        CollectionViewSource.GetDefaultView(model.Scripts).GroupDescriptions.Add(new PropertyGroupDescription(nameof(Models.ScriptDefinition.Group)));
        model.Confirm=(title,text,buttons)=>Task.FromResult(Ask(this,title,text,buttons));
        model.CopyText=Clipboard.SetText;
        model.CloseRequested+=()=>{allowClose=true;Close();};
        model.ErrorPositionRequested+=(line,column)=>{if(line<1||line>CodeBox.LineCount)return;CodeBox.Focus();CodeBox.CaretIndex=CodeBox.GetCharacterIndexFromLineIndex(line-1)+Math.Max(0,Math.Min(column-1,CodeBox.GetLineLength(line-1)));CodeBox.ScrollToLine(line-1);};
        model.PropertyChanged+=(_,e)=>
        {
            if(e.PropertyName is nameof(ScriptTransformViewModel.Code) or nameof(ScriptTransformViewModel.ErrorLine) or null)Paint();
            if(e.PropertyName==nameof(ScriptTransformViewModel.PickerOpen)&&model.PickerOpen)Dispatcher.BeginInvoke(()=>{SearchBox.Focus();SearchBox.SelectAll();},System.Windows.Threading.DispatcherPriority.Input);
            if(e.PropertyName==nameof(ScriptTransformViewModel.Confirming)&&model.Confirming)Dispatcher.BeginInvoke(()=>ConfirmButton.Focus(),System.Windows.Threading.DispatcherPriority.Input);
        };
        bool initialized=false;
        Loaded+=async(_,_)=>{Paint();await model.InitializeAsync();initialized=true;CodeBox.Focus();};
        Activated+=async(_,_)=>{if(initialized)await model.RefreshLibraryAsync();};
        Closing+=ClosingScript;
        PreviewKeyDown+=(_,e)=>
        {
            ICommand? command=Keyboard.Modifiers==ModifierKeys.Control&&e.Key==Key.Enter?model.RunCommand:Keyboard.Modifiers==ModifierKeys.Control&&e.Key==Key.S?model.SaveCommand:
                e.Key==Key.Escape?(model.StopCommand.CanExecute(null)?model.StopCommand:model.Confirming?model.CancelApplyCommand:null):null;
            if(command!=null){if(command.CanExecute(null))command.Execute(null);e.Handled=true;}
        };
    }
    private async void ClosingScript(object? sender,CancelEventArgs e)
    {
        if(allowClose)return;e.Cancel=true;if(closing)return;closing=true;
        try{await Model.CloseAsync();}finally{closing=false;}
    }
    private void HeaderDrag(object sender,MouseButtonEventArgs e)
    {if(e.OriginalSource is not Button && MainWindow.FindButtonForScript(e.OriginalSource as DependencyObject)==null)DragMove();}
    private void ShowMore(object sender,RoutedEventArgs e)
    {
        var menu=new ContextMenu{PlacementTarget=MoreButton,Placement=System.Windows.Controls.Primitives.PlacementMode.Bottom};
        menu.Items.Add(new MenuItem{Header="사본으로 저장",Command=Model.SaveAsCommand});
        menu.Items.Add(new MenuItem{Header="보관함 다시 읽기",Command=Model.ReloadCommand});
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem{Header="삭제",Command=Model.DeleteCommand,ToolTip="예제는 삭제할 수 없습니다"});
        menu.IsOpen=true;
    }
    private void CodeKeys(object sender,KeyEventArgs e)
    {
        if(e.Key!=Key.Tab)return;e.Handled=true;
        if(Keyboard.Modifiers.HasFlag(ModifierKeys.Control)){CodeBox.MoveFocus(new TraversalRequest(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)?FocusNavigationDirection.Previous:FocusNavigationDirection.Next));return;}
        CodeBox.SelectedText="    ";CodeBox.CaretIndex=CodeBox.SelectionStart+4;
    }
    private void CodeScrolled(object sender,ScrollChangedEventArgs e)
    {HighlightShift.X=-e.HorizontalOffset;HighlightShift.Y=-e.VerticalOffset;GutterShift.Y=-e.VerticalOffset;}

    // Python 문법 색. 주석·문자열·숫자·키워드·내장 함수, value/result 강조, 오류 행 배경.
    private static readonly Regex Tokens=new(@"(#.*$)|(""(?:\\.|[^""\\])*""?|'(?:\\.|[^'\\])*'?)|(\b\d+(?:\.\d+)?\b)|\b(def|return|for|in|if|elif|else|while|import|from|as|and|or|not|is|None|True|False|try|except|finally|with|lambda|pass|break|continue|raise|yield|global)\b|\b(str|int|float|bool|len|range|print|join|split|strip|upper|lower|replace|format|round|abs|min|max|sorted|list|dict|tuple|enumerate|zip)\b(?=\s*\()|\b(value|result)\b",RegexOptions.Multiline|RegexOptions.Compiled);
    private static readonly string[] TokenBrush=["NullText","NumberText","Changed","BoolText","Blue","Text"];
    private void Paint()
    {
        var lines=Model.Code.Split('\n');int error=Model.ErrorLine;
        Highlight.Inlines.Clear();Gutter.Inlines.Clear();
        for(int i=0;i<lines.Length;i++)
        {
            var line=lines[i].TrimEnd('\r');
            if(i>0){Highlight.Inlines.Add(new LineBreak());Gutter.Inlines.Add(new LineBreak());}
            var number=new Run((i+1).ToString());
            if(i+1==error){number.Foreground=Brushes.Firebrick;number.FontWeight=FontWeights.SemiBold;}
            Gutter.Inlines.Add(number);
            var span=new Span();
            if(i+1==error)span.Background=new SolidColorBrush(Color.FromArgb(0x38,0xC4,0x2B,0x1C));
            int last=0;
            foreach(Match m in Tokens.Matches(line))
            {
                if(m.Index>last)span.Inlines.Add(new Run(line[last..m.Index]));
                int group=Enumerable.Range(1,6).First(g=>m.Groups[g].Success)-1;
                var run=new Run(m.Value);run.SetResourceReference(TextElement.ForegroundProperty,TokenBrush[group]);
                if(group==0)run.FontStyle=FontStyles.Italic;if(group==5)run.FontWeight=FontWeights.SemiBold;
                span.Inlines.Add(run);last=m.Index+m.Length;
            }
            if(last<line.Length)span.Inlines.Add(new Run(line[last..]));
            if(line.Length==0)span.Inlines.Add(new Run(" "));
            Highlight.Inlines.Add(span);
        }
    }
    internal static int Ask(Window owner,string title,string text,string[] labels)
    {
        int answer=-1;
        var window=new Window{Owner=owner,Title=title,Width=480,SizeToContent=SizeToContent.Height,MaxHeight=Math.Max(200,SystemParameters.WorkArea.Height-50),WindowStartupLocation=WindowStartupLocation.CenterOwner,ShowInTaskbar=false,ResizeMode=ResizeMode.NoResize,FontFamily=owner.FontFamily,WindowStyle=WindowStyle.None,AllowsTransparency=true,Background=Brushes.Transparent};
        window.SetResourceReference(StyleProperty,typeof(Window));
        var panel=new StackPanel{Margin=new Thickness(22)};
        panel.Children.Add(new TextBlock{Text=title,FontSize=18,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,0,0,14)});
        panel.Children.Add(new ScrollViewer{MaxHeight=350,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Content=new TextBlock{Text=text,TextWrapping=TextWrapping.Wrap}});
        var buttons=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,20,0,0)};
        for(int i=0;i<labels.Length;i++){int index=i;var b=new Button{Content=labels[i],Margin=new Thickness(4),Padding=new Thickness(12,6,12,6)};b.Click+=(_,_)=>{answer=index;window.Close();};buttons.Children.Add(b);}
        panel.Children.Add(buttons);
        var frame=new Border{CornerRadius=new CornerRadius(8),BorderThickness=new Thickness(1),Child=panel};frame.SetResourceReference(Border.BackgroundProperty,"Canvas");frame.SetResourceReference(Border.BorderBrushProperty,"Line");window.Content=frame;
        panel.Children[0].MouseLeftButtonDown+=(_,_)=>window.DragMove();window.PreviewKeyDown+=(_,e)=>{if(e.Key==Key.Escape){e.Handled=true;window.Close();}};
        window.ShowDialog();return answer;
    }
}
