## Sift 1.3

### New
- **Compress instead of delete.** A new *Compress big folders* check finds games and apps that Windows' own compression (LZX) would make noticeably smaller, and estimates the space saved before you start. Nothing is deleted and the games and apps still work the same. Folders full of already-compressed files (videos, archives) aren't offered, and programs running from a folder are pointed out. **Undo** puts compressed folders back to normal, and folders that are already compressed can be put back from the same list.
- **Low-space warning** (off unless you turn it on in Settings). A small Sift icon next to the clock checks every 10 minutes and warns when a drive has less free space than the limit you choose (5 to 100 GB). Click the notification to open Sift on that drive's Changes, so you can see what filled it. It starts with Windows only while it's on, and uses very little memory. Right-click the icon to check now or turn it off.
- **Windows components and restore points.** Windows extras now offers Windows' own cleanup of old component versions left by updates (WinSxS), and deleting older System Restore points. Your newest restore point is always kept, and the confirmation says which one.
- **Empty folders & broken shortcuts.** A new check finds folders with nothing in them and shortcuts whose target is gone, in your own folders, Start menu and desktop. Windows, program folders and AppData are left alone, because empty folders there are normal. Empty folders newer than 30 days are skipped (change it in Settings).

### Refinements
- When a Windows tool frees space (like turning off hibernation or cleaning up components), Review shows how much was actually freed.
- Items whose size Windows can't tell in advance show "Unknown" rather than a guess.
