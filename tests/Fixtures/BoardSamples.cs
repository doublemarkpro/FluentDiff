// Deterministic, synthetic image-comparison fixtures. Run with Windows PowerShell:
// Add-Type -Path .\tests\Fixtures\BoardSamples.cs -ReferencedAssemblies System.Drawing.dll
// [BoardSamples]::Write((Resolve-Path .\src\FluentDiff\Samples).Path)
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;

public static class BoardSamples
{
    static Graphics g;
    static Color C(string s) { return ColorTranslator.FromHtml("#"+s); }
    static void Box(int x,int y,int w,int h,string fill,int radius=0,string other=null)
    {
        var rect=new Rectangle(x,y,w,h);
        using(var path=new GraphicsPath())
        using(var brush=new LinearGradientBrush(rect,C(fill),C(other??fill),70f))
        {
            if(radius==0)path.AddRectangle(rect);
            else
            {
                int d=radius*2;
                path.AddArc(x,y,d,d,180,90);path.AddArc(x+w-d,y,d,d,270,90);
                path.AddArc(x+w-d,y+h-d,d,d,0,90);path.AddArc(x,y+h-d,d,d,90,90);
                path.CloseFigure();
            }
            g.FillPath(brush,path);
        }
    }
    static void Dot(int x,int y,int r,string fill)
    {
        using(var b=new SolidBrush(C(fill)))g.FillEllipse(b,x-r,y-r,2*r,2*r);
    }
    static void Print(string text,int x,int y,int size,string color="E4F9EA",string font="Consolas")
    {
        using(var b=new SolidBrush(C(color)))
        using(var f=new Font(font,size,FontStyle.Bold,GraphicsUnit.Pixel))
            g.DrawString(text,f,b,x,y,StringFormat.GenericTypographic);
    }
    static void Track(string color,int width,params int[] pts)
    {
        var p=new Point[pts.Length/2];
        for(int i=0;i<p.Length;i++)p[i]=new Point(pts[2*i],pts[2*i+1]);
        using(var pen=new Pen(C(color),width))g.DrawLines(pen,p);
    }
    static void Via(int x,int y)
    {
        Dot(x,y,6,"209989");Dot(x,y,4,"E5BE6E");Dot(x,y,2,"052A2E");
    }
    static void Part(int x,int y,int angle,bool cap)
    {
        var state=g.Save();g.TranslateTransform(x,y);g.RotateTransform(angle);
        Box(-3,1,52,23,"063732",4);
        Box(-2,-2,50,23,"C6C5B7",4,"838C8B");
        Box(0,0,46,18,"F2F3E1",3,"979F97");
        Box(8,-1,30,20,cap?"E5BB85":"242C34",3,cap?"A6784C":"15191C");
        if(!cap)Print("103",12,1,13,"CECEC1");
        g.Restore(state);
    }
    static void Hole(int x,int y)
    {
        Dot(x,y,29,"BBE5CE");Dot(x,y,26,"126057");Dot(x,y,22,"BA782A");Dot(x,y-1,20,"F7D477");
        g.CompositingMode=CompositingMode.SourceCopy;
        using(var brush=new SolidBrush(Color.Transparent))g.FillEllipse(brush,x-14,y-14,28,28);
        g.CompositingMode=CompositingMode.SourceOver;
    }
    static void Contacts(int y)
    {
        Box(183,y-19,734,38,"054C48",6);
        for(int x=204;x<=905;x+=35)
        {
            if(x==204)Box(x-14,y-14,28,28,"F1BC57",3);
            else { Dot(x,y,14,"B88B47");Dot(x,y-1,13,"F6D683"); }
            Dot(x,y,8,"895623");Dot(x,y+1,7,"101C23");
        }
    }
    static void Processor()
    {
        for(int k=0;k<4;k++)
        {
            var old=g.Save();g.TranslateTransform(505,375);g.RotateTransform(90*k);
            for(int i=-98;i<=98;i+=14)
            {
                Box(i-5,-154,10,42,"967242",4);
                Box(i-4,-151,8,36,"F6EBD9",2,"727A80");
                Box(i-4,-138,8,6,"CAD7D9",1);
            }
            g.Restore(old);
        }
        Box(376,253,260,260,"0A2D29",14);
        Box(375,245,260,260,"10181F",13);
        Box(379,249,252,249,"495058",11,"181F22");
        Box(385,255,240,238,"2B3239",7,"1C2129");
        Dot(404,276,9,"4A5259");Dot(405,277,7,"161D21");
        Print("FD32",431,316,64,"D6DADB","Segoe UI");
        Print("MCU  •  F407",426,397,24,"B6BEC2");
        Print("ARM   26  04",431,437,22,"878F96");
        Print("U1",325,513,19);
    }
    static void Board(bool b)
    {
        g.Clear(Color.Transparent);
        g.SmoothingMode=SmoothingMode.AntiAlias;g.TextRenderingHint=TextRenderingHint.AntiAliasGridFit;
        Box(39,36,1022,699,"023B38",47,"072F31");
        Box(39,30,1022,695,"1F9C83",46,"0C635B");
        Box(43,35,1014,684,"087866",43,"035153");
        string copper="16937D",silk="B0E6D8";
        for(int n=0;n<13;n++)
        {
            int x=421+14*n;
            Track(copper,5,x,223,x,192-4*n,x+55,137-4*n,x+55,83);
            Track("0E8273",5,x,525,x,560+4*n,x-52,612+4*n,x-52,679);
            int y=291+14*n;
            Track("13917D",5,350,y,307-n*5,y,244-n*5,y-63,149,y-63);
            Track("118474",5,655,y,701+4*n,y,766+4*n,y+65,944,y+65);
            if(n%3==0){ Via(x+55,137-4*n); Via(244-n*5,y-63); Via(766+4*n,y+65); }
        }
        for(int i=0;i<6;i++)
        {
            int t=14*i;
            Track(copper,4,670+t,88,670+t,124,738+t,192,901,192);
            Track("189A83",5,327-t,81,327-t,127,260-t,194,166,194);
            Track("168978",4,217+t,676,217+t,611,292+t,536);
            Track("108070",5,741+t,670,741+t,628,868+t,501,868+t,226);
            Via(292+t,536);Via(868+t,226);
        }
        Hole(98,90);Hole(1002,90);Hole(98,662);Hole(1002,662);
        Contacts(84);Contacts(670);
        Print("3V3  GND  SWDIO   CLK",185,108,16);
        Print("GND   RX   TX   PA1   PA2",654,635,16);
        Print("F L U E N T",75,159,22,"CCFEEF");
        Print("SENSOR   /   REV "+(b?"B":"A"),73,191,22);
        Print("UART",78,491,18,silk);
        // Shield, insulator and contacts of the USB connector.
        for(int i=0;i<10;i++)Box(132,309+13*i,53,8,"DDCC9C",2);
        Box(29,282,132,183,"2A3941",13);Box(21,276,135,184,"EAEFEF",13,"899BA4");
        Box(16,270,25,196,"F6F8F8",6,"A0A9B1");
        Box(46,284,99,168,"CAD5DA",9,"8F999C");
        Box(66,304,47,17,"5E6A73",4);Box(66,413,47,17,"5E6A73",4);
        Box(44,354,108,12,"EEF5F3",4);
        Part(222,265,90,true);Part(257,265,90,false);Part(297,244,0,true);
        Part(284,484,0,true);Part(284,451,0,true);
        Part(295,181,0,false);Part(319,144,0,true);
        Box(176,520,104,64,"234A44",26);Box(178,515,100,60,"E5EDF0",25,"828A97");
        Box(184,521,88,47,"ABB5BC",21,"E2EBEB");Print("8.000",194,532,22,"5B666F");
        Print("Y1",142,536,18);
        Processor();
        // LED, jumper position, footprint, and revision lettering change independently.
        for(int j=0;j<3;j++)
        {
            int x=708+j*70;
            Box(x-4,202,41,71,"064339",5);Box(x,201,33,66,"F4EEE4",4,"B1B9AB");
            Box(x-1,212,35,44,"F9F4D6",3);
            string color=j==0?"9CF568":j==1?(b?"FFB522":"906A3D"):"3D7E8E";
            Box(x+4,218,25,32,color,5);
            if(j==0||j==1&&b)Box(x+8,223,17,20,j==0?"EAFFB0":"FFF198",6);
            Print(new[]{"PWR","TX","RX"}[j],x-2,161,19);
            Part(x+6,290,90,false);
        }
        Print("J2",961,157,18);
        Box(946,191,65,348,"092E2E",6);
        Box(953,197,50,332,"343C40",5,"141E22");
        for(int i=0;i<7;i++)
        {
            int y=219+i*48;
            Dot(978,y,15,"101718");Box(970,y-9,17,18,"FFDA77",2,"AE691F");
            Box(971,y-9,12,13,"FFE190",1);
        }
        for(int i=0;i<3;i++){Part(685,466+i*34,0,true);Part(749,466+i*34,0,false);}
        Box(818,402,62,163,"103434",5);Print("JP1",829,374,18);
        for(int i=0;i<3;i++){Dot(849,430+i*52,18,"313D3F");Box(841,422+i*52,16,16,"FFE794",1);}
        int jumper=b?461:409;
        Box(822,jumper,54,94,"183D82",6);Box(822,jumper-4,51,92,"3E96FA",6,"1850A0");
        Box(835,jumper+8,25,16,"103763",3);Box(835,jumper+56,25,16,"103763",3);
        Box(591,565,125,54,"D6F5D4",4);Box(594,568,119,48,"116557",2);
        if(b){ Part(605,584,0,false);Part(657,584,0,false); }
        else { for(int x=605;x<704;x+=26)Box(x,584,17,18,"C5B87B",3); }
        Print("R7    R8",604,537,18);
        Print("FD  /  32",460,608,18,silk);
        Via(173,259);Via(331,259);Via(373,200);Via(937,592);Via(680,416);
    }
    public static void Write(string root)
    {
        var folder=Directory.CreateDirectory(Path.Combine(root,"Images")).FullName;
        using(var bmp=new Bitmap(1100,760,PixelFormat.Format32bppArgb))
        using(g=Graphics.FromImage(bmp))
        {
            foreach(bool b in new[]{false,true})
            {
                Board(b);
                bmp.Save(Path.Combine(folder,b?"Board-B.png":"Board-A.png"),ImageFormat.Png);
            }
        }
    }
}
