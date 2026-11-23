# Features/Panels/FontsPanel (generated file list)

## Features/Panels/FontsPanel/
- `Fonts.Blueprint.cs` (26) FontEntry, FontFileInfo, FontsException : Exception, FontsLibrary - One family of the font list.
- `Fonts.Client.cs` (235) FontsClient : ISingleton<FontsClient> - Everything the Fonts window needs from the internet, with no API key anywhere: Fontsource (api.fontsource.org) the list of families, and a small preview file per family Google Fonts (api.github.com + raw.githubuserconten
- `Fonts.Downloads.cs` (158) FontJob, FontsDownloads : ISingleton<FontsDownloads> - One font being downloaded and installed.
- `Fonts.Installer.cs` (175) FontsInstaller - Installs fonts for the CURRENT USER only (no administrator rights): the file goes to %LOCALAPPDATA%\Microsoft\Windows\Fonts and is registered under HKCU\Software\Microsoft\Windows NT\CurrentVersion\Fonts.
- `FontsPanelControl.cs` (511) FontsPanelControl : Grid - The Fonts panel (a tab of LeftPanelHost ): a search box, a category filter, an "installed only" switch and a wrapping grid of cards.
