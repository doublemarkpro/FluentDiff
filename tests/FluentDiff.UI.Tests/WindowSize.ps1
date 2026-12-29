if (!('FluentDiffSizeCheck' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class FluentDiffSizeCheck {
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h,IntPtr after,int x,int y,int width,int height,uint flags);
    public static void Resize(IntPtr window, int width) {
        double scale=GetDpiForWindow(window)/96d;
        if (!SetWindowPos(window,IntPtr.Zero,0,0,(int)(width*scale),(int)(715*scale),0x16))
            throw new Exception("Could not resize test window");
    }
}
'@
}
function Save-FluentDiffWidth([int]$Width,[string]$Name) {
    if (![FluentDiffWorkspaceSmoke.Native]::IsOwner($window,$app.Id)) {throw 'Window changed'}
    [FluentDiffSizeCheck]::Resize($window,$Width)
    Start-Sleep -Milliseconds 500
    Save-FluentDiffWorkspaceWindow $Name
}
