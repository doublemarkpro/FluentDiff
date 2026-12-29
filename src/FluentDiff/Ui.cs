global using Microsoft.UI.Xaml;
global using Microsoft.UI.Xaml.Controls;
global using Microsoft.UI.Xaml.Media;
global using A=FluentDiff.Appearance;
global using FluentDiff.Core;
using Microsoft.UI.Xaml.Automation;

namespace FluentDiff;
internal static class Ui
{
    public static FontIcon Icon(string glyph,double size=15) => new(){ Glyph=glyph,FontSize=size,
        VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center };
    public static TextBlock Label(string s,double size=13,Brush? color=null) => new(){
        Text=s,FontSize=size,VerticalAlignment=VerticalAlignment.Center,Foreground=color??A.Text,TextTrimming=TextTrimming.CharacterEllipsis };
    public static Button Button(string label,string glyph,Action action,string? tip=null)
    {
        var panel=new StackPanel { Orientation=Orientation.Horizontal,Spacing=7,VerticalAlignment=VerticalAlignment.Center };
        if(glyph!="")panel.Children.Add(Icon(glyph,14));
        if(label!="")panel.Children.Add(Label(label));
        var b=new Button { Style=(Style)Application.Current.Resources["SubtleButtonStyle"],Padding=new(8,0,8,0),
            VerticalAlignment=VerticalAlignment.Center,VerticalContentAlignment=VerticalAlignment.Center,HorizontalContentAlignment=HorizontalAlignment.Center,
            Height=30,MinHeight=0,MinWidth=0,Content=panel };
        AutomationProperties.SetName(b,label.Length>0?label:tip??"");
        if(tip!=null) ToolTipService.SetToolTip(b,tip);
        b.Click+=(_,_)=>action();
        return b;
    }
    public static T At<T>(this Grid grid,T item,int column) where T:FrameworkElement
    {
        Grid.SetColumn(item,column);grid.Children.Add(item);return item;
    }
    public static Grid Columns(params double[] widths)
    {
        var grid=new Grid();
        foreach(double w in widths)grid.ColumnDefinitions.Add(new ColumnDefinition { Width=w<0?GridLength.Auto:w==0?new GridLength(1,GridUnitType.Star):new GridLength(w) });
        return grid;
    }
    public static Visibility Visible(bool b)=>b?Visibility.Visible:Visibility.Collapsed;
    public static SolidColorBrush Mix(SolidColorBrush bg,SolidColorBrush fg,double a)
    {
        var x=bg.Color;var y=fg.Color;
        byte M(byte u,byte v)=>(byte)(u*(1-a)+v*a);
        return new(Windows.UI.Color.FromArgb(255,M(x.R,y.R),M(x.G,y.G),M(x.B,y.B)));
    }
}
