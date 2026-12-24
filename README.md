<div align="center">

<img src="docs/images/logo.png" width="120" alt="Rock Preview logo">

# Rock Preview

**The ultimate file explorer for Windows: find any file instantly, browse with the real Windows 11 Explorer, and preview
anything without opening it.**

One fast app that combines an instant whole-disk file search (like Everything), File Explorer itself, and a preview
pane that understands hundreds of formats, from PSD, CorelDRAW and TIFF to PDF, Office documents, RAW photos and video.
It can search inside your documents too, on your own drives and on network drives.

Press **`Alt+X`** in any app to open it.

[![Latest release](https://img.shields.io/github/v/release/RockySharaf/rock-preview?label=download&color=0067c0)](https://github.com/RockySharaf/rock-preview/releases/latest)
[![Build](https://github.com/RockySharaf/rock-preview/actions/workflows/build.yml/badge.svg)](https://github.com/RockySharaf/rock-preview/actions/workflows/build.yml)
[![License: GPL v3](https://img.shields.io/badge/license-GPL--3.0-blue)](LICENSE)
![Windows 10 & 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078d4?logo=windows)
![.NET 10](https://img.shields.io/badge/.NET-10-512bd4)

**[⬇ Download Rock Preview](https://github.com/RockySharaf/rock-preview/releases/latest)** · **[Get it from the Microsoft Store](https://apps.microsoft.com/detail/9NCCSZW9VVK1)** · [Features](#features) · [Search syntax](#search-syntax) · [Build from source](#build-from-source)

<img src="docs/images/explorer.png" alt="Rock Preview, a file explorer for Windows: a folder of PDF, Excel, Word, PowerPoint, CorelDRAW, Illustrator, Photoshop, TIFF, JPEG and text files shown as thumbnails, with the Photoshop file in the preview pane" width="900">

</div>

---

## Why Rock Preview?

File Explorer's search is slow, and opening a file just to see what's in it wastes time, especially for design files
like PSD, AI or CorelDRAW that take ages to launch. Rock Preview fixes both:

- **⚡ Instant file search**: reads the NTFS Master File Table directly, so millions of files are indexed in seconds
  and every keystroke filters every drive immediately. The index stays live as files change.
- **🗂️ The real Explorer, built in**: not a look-alike. Rock Preview hosts Windows' own Explorer file view and
  navigation pane, so context menus, drag and drop, rename, thumbnails and shell extensions all just work. It can
  replace File Explorer too: folders, This PC and Win+E open in it.
- **Drag and drop with any app**: drag files to Outlook, mail, chat and upload pages, or drop Outlook's mails and
  attachments, and files from anywhere, on a folder, in the address bar too. Dropping copies; hold **Shift** to move
  (**Ctrl** copies, **Alt** makes a shortcut, as in Windows). Files dropped back in their own folder stay as they are.
  Drag pinned folders in the navigation pane up or down to reorder them.
- **👁️ Preview anything**: select a file and see it, without opening another app.
- **🔎 Search inside files**: the words in PDFs, Office documents, emails and design files, and pictures' details, on
  your own folders and, if you switch it on, your network drives.
- **🖼️ Thumbnails of everything**: one click shows your search results, or *every* file in a folder and its
  subfolders at once, as thumbnails.
- **📱 RShare**: right-click files, choose **RShare** and scan the QR code to get them on your phone; the phone's photos
  and files come to the PC the same way. No app on the phone, no account, no cable.
- **⬆️ Updates itself**: a new version installs at night, or at once from **Help › Check for Updates**.

<div align="center">
<img src="docs/images/search.gif" alt="Typing a search in Rock Preview: the results change with each letter, across every drive" width="900">
</div>

## Features

### Instant search
- Indexes NTFS volumes from the Master File Table and keeps up with changes through the USN change journal. Once a month,
  while nobody uses the PC, each drive is read again, so that nothing stays wrong for long.
  Without administrator rights it falls back to fast folder scanning and file-system notifications.
- Every drive, not just the internal ones: exFAT, FAT32 and ReFS drives (Dev Drives too), USB sticks and memory cards
  while they're plugged in (they can still be safely removed), CDs and DVDs, disks mounted in a folder, and mapped
  network drives. Network drives are checked for changes on a schedule and stay searchable while the network is away.
  Drives that appear while the app runs are added within seconds; SUBST drives are skipped so nothing shows up twice.
- Also search any folder, including `\\server\share`, even inside a drive or folder you leave out.
  **Settings › Indexing** shows every drive with how many items it holds.
- Results update as you type. The start of the search box says where they come from: **Everything** in blue, or the
  folder you opened ("Downloads"). Opening a folder searches inside it; `Alt+X` always searches everything. Click the
  folder's name at the start of the box to search everything instead, and **Everything** to go back; it always
  switches, also while folders are selected (it then shows their name) or every file in a folder shows. Select
  folders first to search only inside them ("images"). Everything stays chosen until you open another folder. When a
  search in a folder finds nothing, the empty list says where it looked, with a **Search everything instead** link.
  Until you have clicked the folder's name or Everything once, a small note under the search box points at it and says
  what clicking it does. It shows on two starts at most, never while the Get started window is open, and **Got it**
  ends it for good.
- Results start newest first, **folders before files**, and words match anywhere in a name ("port" also finds
  report); turn on **whole word** to find port alone. With it on, a word that starts or ends with punctuation needs
  no word break there: `.pdf` finds every PDF and `c:\projects\ .cs` the .cs files under that folder. In Chinese,
  Japanese, Korean or Thai, written without spaces, any part of a name matches.
  **Settings › Defaults** changes any of it, with the other match options and **Find words inside files**, and every
  open tab follows. A match option you switch in a window (Search options, the Search menu or its key) stays chosen
  until you switch it again: new tabs, new windows and the next start begin with it, while the other open tabs keep
  theirs (a duplicated tab keeps its own). Sort still changes one tab on its own.
- **Search options**, on the command bar while you search, sets where to look, the kind of file (Audio, Compressed,
  Document, Executable, Folder, Picture, Video) and how words match (case, whole word, path, diacritics, regex). While a
  kind is chosen the button shows it ("Video", with its icon) and splits in two, like Windows' split buttons: the
  **×** half shows every kind again with one click, as **All kinds** does. Each tab keeps its own kind.
- Powerful query language: wildcards, regular expressions, AND / OR / NOT, and functions for size, dates, type,
  extension, attributes, parent folder and more ([syntax below](#search-syntax)).
- As much about each file as Everything shows: besides size, dates modified and created and attributes, the
  **Date Accessed**, **Date Recently Changed**, **Run Count** and **Date Run** columns (right-click a column header to
  show them), and folder sizes if you want them ([more below](#information-about-each-file)).
- **Search inside files**, if you want it: the words in PDFs, Word, Excel and PowerPoint, text files, saved emails
  and design files, and optionally pictures' details (size, DPI, RGB or CMYK, date taken, camera, keywords). A
  **Matching text** column shows the line each file matched, and the preview opens at the match with the words
  highlighted ([more below](#search-inside-files)).
- Select results as in File Explorer: press in the list's empty space (the margin on the left, the gaps between rows,
  the space after the last column) or on a row that isn't selected, away from its icon and text, and drag. A blue box
  selects every row it touches; hold **Ctrl** to add rows to the selection or take selected ones out, and drag past the
  top or bottom to scroll the list along, faster the further out you go.
- Sort by any column, highlight matches, bookmarks for saved searches, export results to CSV / TXT. Names sort with
  their numbers in number order, as in File Explorer: IMG_2 before IMG_10.
- Work with results as in File Explorer. The row or thumbnail under the pointer lights up. **`F2`** (or a slow second
  click on the selected item's name) renames it in place: **Enter** keeps the name, **Esc** leaves it, **Tab** /
  **Shift+Tab** keep it and go on to the next / previous item, and **`F2`** again selects the whole name, then the
  extension. Characters a name can't hold (`\ / : * ? " < > |`) are refused as you type, and changing an extension
  asks first; a name that's taken, and anything else Windows has to ask, gets Windows' own question. **Delete** moves
  the selection to the Recycle Bin and **Shift+Delete** deletes it for good, asking only as the Recycle Bin's
  properties say, as in File Explorer. **`Ctrl+Z`** undoes the last file operation (a rename, a delete to the Recycle
  Bin, a move) with Windows' own undo, as in File Explorer, and **`Ctrl+Y`** redoes it; in the search box **`Ctrl+Z`**
  still undoes typing. When there is nothing to undo, or no tab still open in the window has shown a folder, the status bar
  says *Nothing to undo* (or *Nothing to redo*). Cut items look faded, and **Paste** turns on as soon as files are on the
  clipboard. **`Ctrl+Shift+C`** (**Copy as path**, also in the **⋯** menu) copies the selected items' full paths, each
  in quotes on its own line, in the folder view too.
- The search box remembers your last 20 searches: pressing **Enter** or opening a result remembers one. The arrow at
  the end of the box, or **`Alt+↓`**, lists them; choose one to search it again. **Delete** or the **×** on a row
  forgets one, **Clear search history** all of them. Turn it off in **Settings › General › Remember searches**.
- `rockpreview-cli` for scripting searches from the command line.

### Information about each file
Everything's extra columns, searches and sorts are all here, with the same options in **Settings › Indexing**:

| Column | Search | What it is | Option (default) |
|---|---|---|---|
| Date Accessed | `da:yesterday` | When the file was last opened, from the drive's file table (or the folder listing) | Kept in the index: off, as in Everything. Off, it's read from the disk when shown or searched, which is slower |
| Date Recently Changed | `rc:today` | When the app saw the file created, changed, moved or renamed (permissions and attributes count too, as in Everything) | On. *Reach back with the change journal* fills it from NTFS change journals at startup, so it goes back days, not just to when the app started |
| Run Count, Date Run | `runcount:>2`, `dr:thisweek` | How often you opened the file from the results (Enter or double-click), and when last. Right-click › *Set Run Count...* changes it | On. Kept in `Run History.csv` in Everything's format; *Import* brings in Everything's own |
| Size, for folders | `folder: size:>1gb` | The size of everything in the folder, kept up to date as files change | Off, as in Everything |

What they cost, measured on a PC with 3.17 million files and folders: date accessed adds 27 MB of memory (8 bytes
each); folder sizes add nothing (a folder's size takes the place it already has) and are worked out in 78 ms; recent
changes take about 60 bytes for each file that changed (1.8 MB for 31,758 changes). Run history is a small file.
Turning on date accessed reads the drives again once, in the background; everything stays searchable meanwhile.

### Search inside files
Off unless you choose it, in Setup or **Settings › Indexing › Search inside files**, which offer three choices and show
what each costs on your PC, worked out from the number and size of your files (for example "About 30 MB for 4,000
documents; the first pass takes about 2 minutes in the background"):

| Choice | What is read |
|---|---|
| Search files by name | Nothing: names only, as before |
| Also search inside documents | The words in PDF, Word, Excel and PowerPoint (97 and later: .doc, .xls and .ppt as well as .docx, .xlsx and .pptx), OpenDocument, text, RTF, HTML, saved emails (EML, MSG: subject, sender, recipients, text and attachment names) and design files (PSD's text layers; the text of AI and IDML files; InDesign and EPS files' title, description, keywords, fonts and plates, not their layout's text). Only the text: never the pictures in a PDF, a document's layout or a design's pixels; at most the first 1 MB of text per file |
| Also search inside documents and pictures' details | Also pictures' size in pixels, resolution (DPI), colour mode (RGB or CMYK), date taken, camera, place, title and keywords, read from their headers only |

- It reads your own folders (Desktop, Documents, Downloads, Pictures and OneDrive) unless you add drives, folders or
  network shares, or leave some out. Keys, certificates, password stores, password exports, recovery codes and app data
  are never read (they are known by their names).
- Network drives are searched by name until you switch on **Network drives** under **Settings › Indexing › Folders to
  search inside** (every mapped drive and share the app searches by name, ones mapped later too); the window asks once
  when it sees one. They're read over the network, at most at the network speed limit.
- The first pass runs in the background at low priority, newest and most-opened files first, and slows down while you
  use the PC; it waits while on battery (unless you allow it) and while the app runs as administrator. After that only
  files that change are read again, as the name index sees them change. Settings shows how far it is and which files
  couldn't be read, and why (password-protected, too big, …); pause it there for an hour or until you resume.
- On a print shop's 10 TB NAS (about 850,000 print PDFs) the text index comes to about 0.7 GB; the first pass is most
  of a day of reading (about 15–22 hours at full speed, at most 8 MB/s), reading about 200–700 GB over the network
  depending on how many pages the PDFs have.
- Text in scans and screenshots isn't read yet: reading it (OCR) is planned, and **Settings › Indexing** lists it as
  coming later.
- With **Search › Match inside files** on (the default, set in **Settings › Defaults**), a plain search word of three or
  more letters also finds files with that word inside (in Chinese, Japanese or Korean, two characters; a longer run
  of those matches names only, so use `content:` for it); files matched by name come first, then those matched only
  inside files; **Match Case** and **Match Diacritics** apply inside files too, while with **Match Path** or **Regex** on
  search words match names only (the status bar says NAMES ONLY). `content:` searches only inside files. The
  **Matching text** column (hide it from the column header's
  menu) shows the matching line, with the page, slide, sheet or line it is on; the tooltip shows all of it. Scrolled
  past the line to the files matched only inside, it moves right after Name, then the location and size; back above
  the line, the columns are as you set them.
- The preview opens at the match: text files scroll to the line with the words highlighted, Word and PowerPoint files
  show their text highlighted (**Show original** brings back their own preview), workbooks open the sheet, PDFs open
  the page, and pictures say which field matched.

### Windows 11 File Explorer, inside
- Hosts the genuine Explorer file view (`ExplorerBrowser`) and navigation pane (`NamespaceTreeControl`) —
  Home, Gallery, your pinned folders, This PC, Network.
- A pixel-faithful Windows 11 frame: tabs, breadcrumb address bar, command bar with Explorer's own icons
  (New, Cut, Copy, Paste, Rename, Share, Delete, Sort, View), search box, status bar and view switcher.
  Sizes, colours and behaviour were measured from Explorer itself, not guessed.
- **This PC** opens as Explorer shows it: drive tiles with a storage bar (red when nearly full) and "X GB free of
  Y GB", locked BitLocker drives with their lock. Other folders open in Details; **View** switches either.
- The real shell **New** menu, the Windows **Share** sheet, Properties, Select all / none / invert.
- The navigation pane keeps **Quick access** (Home, Gallery, your pinned folders) at the top while This PC and the
  drives scroll below it; its header folds it away, and the line under it drags to make it taller or shorter (each
  part scrolls on its own). It shows only the folders you pinned, not the ones Windows adds as frequent. Right-click
  Home, Gallery, OneDrive, Network or Linux to take it out; **Settings › Defaults** brings it back. Opening a folder
  doesn't unfold the tree down to it (File Explorer's *Expand to open folder*, in **Settings › Defaults**). Cloud
  drives File Explorer shows there (Dropbox, Google Drive, iCloud Drive, a work OneDrive) and your linked phone come
  after OneDrive, as in File Explorer.
- **Up** selects the folder you came from; **Back** and **Forward** select the item that was selected when you left,
  and their tooltips name where they go. A folder they select that way doesn't narrow a search: it still looks in the
  open folder until you change the selection. Press **Back** to close a search and **Forward** brings its results back.
- Right-click a folder, in the file view or the navigation pane, for **Open in new tab**, or middle-click it in the
  navigation pane: it opens in a new tab behind the one you're on. Double-click a shortcut to a folder and it opens in
  the same tab (**Back** returns).
- The command bar's **View** marks the folder's layout, and **`Ctrl+Shift+1`** … **`Ctrl+Shift+8`** switch it, Extra
  large icons to Content, as in File Explorer. **Sort** lists the folder's own columns (Date deleted in the Recycle
  Bin, Album in a music folder), with the current one and its direction checked; **More...** picks other columns.
  **Extract all** shows for a selected ZIP (and 7z, RAR, TAR and the other archives this Windows opens) and inside
  one, and runs Windows' own extraction.
- In a narrow window, the buttons the command bar has no room for are in its **…** menu, by name and with their own menus.
- With several files selected, the status bar shows their total size, without opening or downloading any.
- **New folder** (`Ctrl+Shift+N`) gets Windows' own name in your language, is ready to rename, and can be undone; it
  works in libraries too.
- The address bar remembers the folders you type. The arrow at its right end (or **`Alt+↓`** while typing, or **`F4`**
  again) lists them, then File Explorer's own typed addresses; they are suggested as you type too. Right-click the bar
  for **Delete history** (also in **Settings › General**).
- Folders you browse in Rock Preview count toward File Explorer's **Frequent folders** and its jump list too.
- Right-click the taskbar button for the 15 folders and files you opened lately, the newest at the bottom.
- Close the last tab and the next time Rock Preview opens (`Alt+X`, the tray) it starts where File Explorer's *Open
  File Explorer to* says (Home, This PC, Downloads or OneDrive).
- Close Rock Preview while a copy, move or delete it started is still running and that finishes first: the program
  ends once it's done, and an update waits for it.
- Running as administrator, Windows doesn't let other apps drop files on Rock Preview; a bar says so the first time. The
  files and programs you open from it still get your normal rights, as from File Explorer: **Run as administrator** in a
  program's right-click menu gives it more.
- The address bar runs what isn't a place in the open folder, as File Explorer's does: `cmd`, `powershell`, `wt`,
  `notepad notes.txt`; a web address opens in the browser.
- Right-click a file: **Open**, then **Open file location** (in search results), then **Open with**, then
  [**RShare**](#rshare-files-to-and-from-your-phone), which sends one or several to your phone.
- **View › Hidden items** shows hidden files and folders (File Explorer's own setting).
- Plug in a USB drive and a small window offers to open it, one click, in place of Windows' AutoPlay (**Settings ›
  Defaults**).
- Light and dark themes, the file view included.

### Tabs
Like Windows 11 File Explorer, one window holds several folders and searches as tabs along the top:

- **`Ctrl+T`** or **+** opens a tab where File Explorer's *Open File Explorer to* says (Home unless you changed it); **`Ctrl+W`**, the tab's **×** or a middle click closes it (closing the
  last tab closes the window). **`Ctrl+Tab`** / **`Ctrl+Shift+Tab`** move between tabs, and tabs can be dragged into
  another order.
- Each tab keeps its own folder, Back/Forward history, search, results, sort and Thumbnails view. Switching is instant:
  the other tabs stay open in the background, nothing loads again.
- **Drag a tab out of the strip**, as in Chrome, and it opens as a window of its own where you let go; the window
  follows the pointer while you drag. Drag it onto another Rock Preview window's tabs to move it there instead, then
  on along that strip to place it. A window's only tab brings the window along, so two windows become one. The tab
  moves as it is: its folder, Back/Forward, selection and scroll position, search and results, without loading again.
- Right-click a tab to duplicate it, open its folder in a new window, move the tab itself to a new window, or close
  the others. Right-click folders in the search results to open them in new tabs.
- **`Ctrl+N`** opens a new window on the current tab's folder (the folder being searched, while results show),
  maximised when this one is, otherwise a little below and to the right of it. A minimised window that comes back
  (`Alt+X`, the tray, Win+E) comes back maximised if it was.
- Folders opened from Windows (when Rock Preview replaces File Explorer) and **Win+E** open as a new tab in
  the window you used last. **Settings › General › Open folders in tabs** turns that off for a new window each time.
- Drag files onto a tab and hold them there: the tab opens, to drop them in its folder. Let go on the tab itself and
  they go into its folder.

### Preview pane — hundreds of formats
| Kind | Examples |
|---|---|
| Images & RAW | JPG, PNG, GIF, WebP, AVIF, HEIC, JXL, TIFF, BMP, TGA, DDS, ICO, SVG, CR2/CR3, NEF, ARW, DNG, RAF… |
| Design | **PSD**, **CorelDRAW (CDR)**, **Illustrator (AI)**, **InDesign**, Affinity, Krita, XCF, Figma, XD, EPS |
| Documents | **PDF** (multi-page), Word, Excel, PowerPoint, Visio, OpenDocument, RTF, XPS, EPUB, email (EML/MSG) |
| CAD & 3D | DWG, DXF, STL, OBJ, 3MF, FBX, Blender, SketchUp |
| Media | MP4, MKV, MOV, AVI, WebM, MP3, FLAC, WAV, OGG… |
| Code & text | 100+ languages and config formats, CSV/TSV tables, JSON, XML, Markdown, logs |
| Other | Archives (ZIP, 7z, RAR…), fonts, executables, certificates, and a hex view for anything else |

Office and other installed shell preview handlers are hosted in place; embedded thumbnails are used where a format has one.
While one loads a file you can go on working, and pick another file without waiting for it.
When an Office program is busy (a hidden copy can wait on a message nobody sees), Rock Preview shows the file's text or
a simpler view meanwhile, and the line under the preview says so, naming the program when it can. Hover that line for
what to do: close that Office program (in Task Manager if none of its windows is open) and select the file again.
A previewer that hasn't shown a file after 15 seconds, or failed after a wait, isn't started for that file again while
Rock Preview runs, and after two such files in a row it is left out for every file: the simpler view shows at once.
**Show original** above it asks the previewer anyway, and once it is quick again it is used as before.
Videos and songs are opened only when you press **Play**, so the one selected can still be deleted, renamed or moved.
Selecting a file that is only online (OneDrive and other cloud drives) doesn't download it: you see Windows' picture of
it or its details, and **Download and preview** gets the file.
Objects embedded in an RTF document are never loaded; the picture or text saved with them shows.

### Thumbnails
Press **Thumbnails** (or `Ctrl+Shift+X`) to see files as pictures:

<div align="center">
<img src="docs/images/thumbnails.gif" alt="A folder of PDF, Illustrator, TIFF, Excel, CorelDRAW, text, JPEG, Photoshop, PowerPoint and Word files switching to thumbnails, then previews of several of them" width="900">
</div>

- **While searching**, the files you found switch to thumbnails, wherever on the disk they are, and every file inside
  a folder you found (and its subfolders) comes too, as on a folder. Search `holiday` and a folder called *Holiday
  2025* shows its photos. With the **Folder** filter you see the folders themselves.
- **In a folder**, every file in it *and all its subfolders* appears at once, straight from the index — perfect for
  "show me all the images in this project". They come in the order the folder showed them (newest first in
  Downloads, for example); **Sort** changes it. Press Thumbnails again to go back to the folder.

The arrow next to it shows the same files as a list instead (`Ctrl+Shift+Z`), or only the folder's own files.

**Everyday files** (next to Thumbnails while it shows files) keeps it to what people look at: pictures (camera raw
too), videos, music, PDFs, documents, e-books, design and 3D files, fonts and ZIP/RAR/7z archives. Code, settings,
logs, program and system files are left out, in a folder and in a search alike. It's on until you turn it off; turn it
off to see every file. The arrow beside **Everyday files** picks which kinds count, one click each; **Settings ›
Thumbnails** also adds extensions of your own, like `md` or `json`; **Reset** brings back the usual.

**Instant thumbnails** (**Settings › Thumbnails**, off until you turn it on) keeps small copies on disk of the
thumbnails you have seen, so they appear at once, also after a restart; the card says how much space that would take
for the files on your PC. You type the limit in GB, as much as you want to give it (the link **Use 3 GB: enough for
everything on this PC**, with your PC's own figure, sets the limit to the estimate), and choose the folder; a new
folder starts empty, and the thumbnails saved in the old one are deleted. You also choose what is kept: pictures,
videos and documents, and file types never to keep (`pdf`, for example); switching a kind off deletes its saved
thumbnails. Pictures are kept longest: when it is full, thumbnails of documents are dropped first, then videos, then
the oldest pictures, and a bar says so once for each limit, with **Raise the limit** (not when it already holds as
many thumbnails as it can). **Clear** empties it; turning it off deletes it.

At **Home**, Thumbnails shows the files you opened lately (Windows' Recent files), as pictures.

A folder the index doesn't have (left out in **Settings › Folders**, on a drive that's turned off, or not read yet)
is read straight from the disk instead, and kept up to date while it shows. A bar says why its files don't show up in
searches, with **Show them in searches** to add them. With [search inside files](#search-inside-files) on, searching
there finds words inside the files the text index has read, under any name the folder goes by (a SUBST letter's
folder, a mapped drive's letter or its share, where a link points), and from the moment you click **Show them in
searches**, without opening the folder again. While a folder is still being read, the view says so instead of
looking empty. The first few times a folder stays open for a few seconds, the Thumbnails button glows briefly, until you
use Thumbnails (10 times at most).

<div align="center">
<img src="docs/images/search.png" alt="Instant search results with highlighted matches" width="900">
</div>

### RShare: files to and from your phone
Send files between this PC and a phone, with no app and no account:

1. Right-click a file or folder, or several you selected, and choose **RShare**; or press **RShare** at the right end of
   the command bar (just a phone in a narrow window; also **Settings ⌄ › File › RShare...**). A small window shows a QR
   code; what you had selected is already on the phone's list.
2. Scan the code with the phone's camera: a page from this PC opens in its browser.
3. There, **Send files to this PC** takes photos, videos and other files from the phone, and **Save** gets the ones the
   PC offers. Pictures and videos have **Open** too, to keep them with the phone's photos.

To offer more, drop files and folders on the window, or select them and choose **RShare** again; a folder arrives as a
.zip. What the phone sends is saved in the folder you had open, or in Downloads (**Change...** picks another), and never
replaces a file: a second *photo.jpg* becomes *photo (2).jpg*. Windows treats these files like downloads. One phone at a
time can use a code; **New code** is for another one.

It works from Windows' own File Explorer too: select the files there and right-click. Where **RShare** is then depends on
the version you have; **Settings › General › RShare in File Explorer** takes it out again:

- **The Microsoft Store version** has **RShare** in the menu Windows 11 opens first (the newest versions of Windows 11
  collect what apps add there under **App extensions**). Windows allows that only to apps installed as a package, which
  the version from GitHub isn't.
- **The version from GitHub** has it under **Send to › RShare**; on Windows 11 that is under **Show more options** (or
  hold `Shift` while you right-click). The installed version adds it by itself the first time it runs, a portable copy
  when you turn the setting on. Windows passes a few hundred files at a time this way and does nothing at all with more:
  put those in a folder and send that.

The phone can reach this PC only while that window is open, and only over your own network; after 15 minutes in which no
phone uses it, it stops by itself. Files go straight between the phone and the PC, not over the internet, and aren't
encrypted on the way, so use a network you trust. It doesn't work while Rock Preview runs as administrator.

If the page doesn't open on the phone:

- Put it on the same Wi-Fi as the PC, not a guest network, and turn mobile data off if the phone keeps using that.
- Windows asks once whether Rock Preview may use the network: choose **Allow**. If you didn't, turn it on in **Windows
  Security › Firewall & network protection › Allow an app through firewall**. The Microsoft Store version doesn't need
  to ask on a private network.
- If the window says Windows has the network marked Public and it is your own Wi-Fi, set it to **Private network** in
  Windows Settings (the window has a link).

### Use it instead of Windows File Explorer (optional)
Turn on **Settings › General › Use instead of Windows File Explorer** (or the same box in Setup) and Rock Preview
takes over:

- opening folders and drives (from the desktop, the Start menu and other apps), **Win+E**, and **This PC**;
- **File Explorer's taskbar button**: it becomes Rock Preview's, in the same place, and every Rock Preview window groups
  under it.

Inside Rock Preview, folders open in the same window, and folders opened from Windows open as a new tab in
the window you used last (or in a new window: **Settings › General › Open folders in tabs**). Untick the box (or
uninstall) and File Explorer comes back exactly as it was: Rock Preview keeps a copy of everything it changes
and puts it back. Only your own Windows account is affected. **Settings ⌄ › Open in File Explorer** (the arrow next to
the gear) always opens the real File Explorer.

One thing Windows doesn't allow: folders **double-clicked on the desktop** still open in File Explorer. The desktop is
part of File Explorer and opens them itself, without asking the settings other apps use (tested on Windows 11), and
Rock Preview doesn't patch File Explorer to change that.

## Install

1. Download **`RockPreview-Setup.exe`** from the [latest release](https://github.com/RockySharaf/rock-preview/releases/latest)
   and run it. Choose *Just me* (no administrator needed) or *Everyone on this PC* (in Program Files, or in a new folder
   of its own that setup lets only administrators change; it says so when a folder won't do). Instant indexing, a desktop
   shortcut, *Start with Windows* (so `Alt+X` opens Rock Preview at any time), *Use it instead of Windows File
   Explorer* and new-version notices are all on by default; untick any you don't want. When setup finishes, a small
   window in the corner gives a short tour, ticking off each step as you try it: `Alt+X` to hide Rock Preview
   and bring it back, clicking a folder's name in the search box to search everything, Thumbnails, subfolders, Sort,
   and choosing which folders to search. **Help › Get Started** shows it again. After an update that adds a step, the
   same window shows the new steps once ("New in Rock Preview"), so updating doesn't skip them.
   Setup also asks whether to **search inside files**: names only (the default), also inside documents, or also
   pictures' details, each with its size and first-pass time worked out from your folders. Change it, or add drives
   and network folders, any time in **Settings › Indexing**; the app offers it once if you install without choosing.
   It keeps itself up to date (see [Updates](#updates)). You can run the new Setup too: it closes the running copy
   (wherever it runs from), replaces it and keeps your settings and earlier choices.
   An older copy is replaced wherever it is, under either name (an install from when the app was called Ultimate File
   Explorer moves to the Rock Preview folder): its shortcuts, start with Windows and Settings › Apps entry go, your
   taskbar pin opens the new one, and your settings and search index stay (the app checks the index when it starts and
   builds it again if it can't use it).
2. Prefer no install? Download **`RockPreview.exe`** — the portable version runs from any folder or USB stick.
3. Or get it from the **[Microsoft Store](https://apps.microsoft.com/detail/9NCCSZW9VVK1)**: Microsoft signs it, so it
   installs without a warning, and the Store keeps it up to date. See [Microsoft Store version](#microsoft-store-version)
   for what works differently there.

Both are self-contained: nothing else (not even .NET) needs to be installed. Uninstall the installed version in one
click from the app's **Settings › About › Uninstall** (or from Windows' **Settings › Apps**): the program, its shortcuts,
start with Windows and the instant-indexing service go, folders and Win+E go back to File Explorer, and your settings and
search index stay unless you tick *Also delete my Rock Preview settings and search index*. Windows may also ask
for permission (to remove the service, or an install for everyone). If another account on this PC still uses it in place
of File Explorer (signed in or not), or its settings can't be checked, it says so and removes nothing until that account turns it off (a
local account that was deleted from this PC doesn't count; for an account Windows can't name that your organization
has confirmed is gone, an administrator can delete its profile instead). In a portable copy run while Rock Preview is
also installed, Uninstall removes the installed copy and leaves what the portable copy set up for itself,
and says so: open the portable copy again afterwards for Remove from this PC.

The portable version has no Settings › Apps entry. If it set Windows up for itself (*Use instead of Windows File
Explorer*, *Start when Windows starts*, *RShare in File Explorer* or instant indexing), **Settings › About › Remove from this PC** turns all of that
off, with the same question about your settings and search index, and keeps the program file (`RockPreview.exe`, or
whatever you renamed it to): delete it afterwards. The instant-indexing service is one for the whole PC, so it stays if
other accounts on this PC use it too (not a local account deleted from this PC). If the copy set nothing up, deleting
its file is all there is to do.

> **Instant indexing, approved once.** Reading a drive's Master File Table needs administrator rights, so Setup offers
> *Instant indexing for all drives*: it installs the small **Rock Preview Service** and Windows asks for permission one
> time. After that Rock Preview runs as a normal app (no more prompts) and the service reads the drives for it, like
> Everything's service. You can also turn it on later from the yellow bar or **Settings › Indexing**. Without it,
> Rock Preview still works: it indexes by scanning folders. New files still show up at once, but the first index
> takes longer. After that, each start usually only reads the folders that changed meanwhile (see the
> [Microsoft Store version](#microsoft-store-version), which works the same way). When the service itself changes, an
> update replaces it too (stopped, replaced and started again; Windows asks for permission); if that was declined, the
> app offers it in its yellow bar when it starts.

> **Windows SmartScreen** may say "Windows protected your PC" because the download isn't code-signed. Click **More
> info › Run anyway**. The [Microsoft Store version](#microsoft-store-version) installs without the warning.

### Microsoft Store version

Rock Preview is in the **[Microsoft Store](https://apps.microsoft.com/detail/9NCCSZW9VVK1)**. It's the same program,
but Microsoft signs it, so Windows installs it without a warning, and the Store installs, updates and uninstalls it. A
few things work differently there:

- **Instant indexing is optional**: unless you turn it on, the Store version builds its index by scanning folders.
  New, changed and deleted files show up at once either way, but the first index takes longer. After that, each start
  usually only reads the folders that changed while Rock Preview was closed: Windows keeps a list of them for each NTFS
  drive. When that list doesn't reach back far enough (after some days, or a day of heavy use), and on drives without
  one (FAT32, exFAT), the drive is read again in the background. Searches work meanwhile. Turn instant indexing on in
  **Settings › Indexing** and Windows asks for permission each time Rock Preview starts (if it started with Windows,
  when you first open its window); a small helper then reads the drives in seconds until you exit Rock Preview, which
  closing its window to the tray doesn't do. It needs a Windows account that is an administrator. Rock Preview never
  runs its own window as administrator (there's no **Run as Administrator**), so dragging files in keeps working. If the
  GitHub version's Setup installed the **Rock Preview Service** for you on this PC, that service reads the drives for
  the Store version instead, with no prompts.
- **Use instead of Windows File Explorer** isn't in it: the Store version leaves File Explorer as it is.
- [**RShare**](#rshare-files-to-and-from-your-phone) is in the menu Windows 11 opens first when you right-click files in
  File Explorer.
- **Start when Windows starts** is off until you turn it on: Rock Preview offers it once when it first starts, and
  **Settings › General** has it. Task Manager's **Startup apps** can turn it off too. With it on, the hotkey works
  right after you sign in and the drives are caught up by the time you search.
- When the Store updates it, Rock Preview asks Windows to start it again in the tray.
- There's no Setup and no update check: the Store does all of that. Uninstall it from Windows'
  **Settings › Apps**.

### Updates

Rock Preview updates itself; there is nothing to click. Once a day it asks GitHub for its latest release. A newer one
installs at the time set in **Settings › General › Update automatically** (11:00 PM unless you change it), even with Rock
Preview open (it opens again after), or the next time the PC is on. It also installs when Rock Preview is closed to the
background, and comes back there. An update never cuts a copy, move or delete short, and one that starts while no window
is open doesn't close a window you open meanwhile: it waits for the next quiet moment.

**Help › Check for Updates** checks right away and installs a newer version at once. An update downloads the newest
installer from GitHub, however many versions came out since, checks it against the size and SHA-256 GitHub gives for it,
and updates the installed copy in place: the app closes and opens again a few seconds later, with your settings, index,
bookmarks and choices (shortcuts, start with Windows, File Explorer's place, instant indexing, search inside files) as
they were. If it can't, it says why and the version you had opens again.

A copy installed for everyone, or run as administrator, doesn't update by itself, as Windows has to ask for permission:
**Help › Check for Updates** (or the tray icon's menu) installs the new version. The portable copy opens the release page
there instead. **Settings › General** says so in both. Turn the daily check off in Setup or **Settings › General**, and
nothing installs by itself either. Turning on instant indexing asks Windows for permission once: updates don't ask again
unless the service itself changes.

The [Microsoft Store version](#microsoft-store-version) doesn't do any of this: the Store updates it, and
**Help › Check for Updates** opens its page in the Store.

## Keyboard shortcuts

| Keys | Action |
|---|---|
| `Alt+X` | Open or hide Rock Preview from any app (change it in **Settings › Keyboard**) |
| `Ctrl+T` | New tab |
| `Ctrl+W` | Close the tab (the last one closes the window) |
| `Ctrl+Tab` / `Ctrl+Shift+Tab` | Next / previous tab |
| `Ctrl+F` / `Ctrl+E` | Search |
| `Ctrl+L`, `Alt+D`, `F4` | Type a path in the address bar (`F4` or `Alt+↓` while typing lists the addresses typed before) |
| `Alt+↓` in the search box | Earlier searches |
| `Alt+←` / `Alt+→` / `Alt+↑` | Back / Forward / Up (the mouse's Back and Forward buttons too) |
| `Alt+P` | Show or hide the preview pane |
| `Ctrl+Shift+X` | Thumbnails: the search results, or every file in the folder and its subfolders |
| `Ctrl+Shift+Z` | Every file in the folder and its subfolders, as a list |
| `Ctrl+Shift+N` | New folder |
| `F2` | Rename (in place, for one search result; `Tab` goes on to the next) |
| `Delete` / `Shift+Delete` | Move to the Recycle Bin / delete for good |
| `Ctrl+Z` / `Ctrl+Y` | Undo / redo the last file operation (in the search box, `Ctrl+Z` undoes typing) |
| `Ctrl+Shift+C` | Copy as path: the selected items' full paths, in quotes |
| `Ctrl+Shift+1` … `Ctrl+Shift+8` | Folder layout: Extra large, Large, Medium, Small icons, List, Details, Tiles, Content (in search results `1` `2` `3` are thumbnail sizes, `6` Details) |
| `Alt+Enter` | Properties |
| `Ctrl+P` | Print the selected files |
| `F5` | Refresh |
| `Ctrl+I` `Ctrl+B` `Ctrl+U` `Ctrl+M` `Ctrl+R` | Match case / whole word / path / diacritics / regex |
| `Ctrl+1` … `Ctrl+8`, `Ctrl+9` | Sort by Name, Path, Size, Extension, Type, Date Modified, Date Created, Attributes; Date Recently Changed |
| `Ctrl+D` | Bookmark the current search |
| `Ctrl+,` | Settings (also the gear on the command bar; its arrow has the rest of Explorer's **⋯** menu) |
| `F10`, or `Alt` by itself | Go to the command bar: the arrows move along it, `Enter` or `↓` opens a button's menu, `Esc` goes back |
| `Ctrl+N` | New window, on the current folder |
| `Esc` | Clear the search / back to the folder |
| `F1` | Help: how to use Rock Preview, every key, and the search syntax |

## Search syntax

| Query | Finds |
|---|---|
| `invoice 2024` | names containing both words |
| `report \| summary` | either word |
| `!tmp` | names *not* containing "tmp" |
| `*.psd` | wildcards (`*` any text, `?` one character) |
| `"annual report"` | an exact phrase |
| `ext:psd;ai;cdr` | design files |
| `size:>100mb` | files over 100 MB |
| `dm:today` · `dm:lastweek` | modified today / last week |
| `da:yesterday` · `dc:2024` | accessed yesterday / created in 2024 |
| `rc:today` | created, changed, moved or renamed today |
| `runcount:>2` · `dr:thisweek` | opened more than twice / opened this week (from the results) |
| `parent:"D:\Photos"` | items directly inside a folder |
| `path:projects logo` | match against the full path |
| `regex:^IMG_\d{4}\.jpg$` | a regular expression |
| `audio:` `video:` `pic:` `doc:` `zip:` `exe:` | built-in type filters |
| `content:invoice` | files with a word starting with "invoice" inside (with [search inside files](#search-inside-files) on) |
| `content:"annual report"` · `ww:content:report` | words next to each other / exactly that word |
| `content:INV-2024` · `content:inv*24` | a code, whatever its separators / a wildcard within one word |
| `title:` `subject:` `author:` `keywords:` (`tags:`) `comment:` (`description:`) | a word in that field (documents' properties, pictures; an email's subject is `subject:`, its sender `author:`) |
| `from:` · `to:` | an email's sender / recipients (To and Cc) |
| `dpi:<300` · `cmyk:` · `rgb:` · `colormode:gray` | pictures' resolution and colour mode (`cmyk: logo` = CMYK pictures named or tagged "logo") |
| `width:>=3000` · `dimensions:2480x3508` · `orientation:portrait` | pictures' size in pixels |
| `datetaken:2023` · `camera:canon` · `gps:` | date taken, camera, with a place |
| `pagecount:>20` · `contentstatus:failed` | pages, slides or sheets / files that couldn't be read |

Press `F1` in the app for the complete reference (the help's **Search syntax** part; Search options › **Search syntax** opens it there).

## Command line

```text
RockPreview.exe [search text]        open with a search
RockPreview.exe -path "D:\Projects"  open a folder
RockPreview.exe -explorer [-path X]  a new tab in the window used last, like File Explorer (at X, or where it opens)
RockPreview.exe /select,"D:\a.pdf"   open the item's folder with it selected (also -select <path>)
RockPreview.exe -rshare "D:\a.pdf"   open RShare with these files on the phone's list (what Send to › RShare runs)
RockPreview.exe -admin               restart elevated (instant NTFS index; does nothing in the Store version)
RockPreview.exe -startup             start in the background
RockPreview.exe -exit                close the running instance
rockpreview-cli ext:pdf size:>10mb   search the saved index from a script (-h for options; -da, -run-count add columns)
rockpreview-cli content:invoice      search inside files too, from the text index (-match-content: plain words too)
```

`rockpreview-cli` writes UTF-8 to a file or another program. When you pipe its output on in PowerShell, run
`[Console]::OutputEncoding = [Text.Encoding]::UTF8` first, or names with accents come out wrong.

## Build from source

Requirements: Windows 10 or 11, the [.NET 10 SDK](https://dotnet.microsoft.com/download). `build\Publish.ps1` also builds
the Microsoft Store version's entry for File Explorer's menu, which needs the C++ build tools (Visual Studio's *Desktop
development with C++*).

```powershell
git clone https://github.com/RockySharaf/rock-preview.git
cd rock-preview
dotnet build -c Release
dotnet test
# Self-contained single-file builds: dist\RockPreview-Setup.exe and dist\RockPreview.exe
powershell -ExecutionPolicy Bypass -File build\Publish.ps1
```

### Project layout
| Project | What it is |
|---|---|
| `src/Anything.Core` | The index (compact in-memory file table), NTFS MFT reader, USN journal monitor, folder scanner, query parser and search engine |
| `src/Anything.Preview` | The preview pane and renderers for every supported format, plus the thumbnail provider |
| `src/Anything` | The Windows app: Explorer hosting, Windows 11 chrome, results list and thumbnails, setup |
| `src/Anything.Cli` | `rockpreview-cli` |
| `src/RShareMenu` | **RShare** in Windows 11's right-click menu, in the Microsoft Store version |
| `tests/Anything.Tests` | Unit tests for indexing and search |

## Privacy

Rock Preview runs entirely on your PC. It has no telemetry and no account. Its index and settings stay in
`%LOCALAPPDATA%\Rock Preview` and `%APPDATA%\Rock Preview` (with `Run History.csv`, which files you opened from the
results and when; **Settings › Indexing › Run history** turns it off or clears it). The settings and the run history each
have a `.bak` copy beside them, used when their file can't be read.

Search inside files is off unless you choose it. When it's on: a copy of each document's text (up to 1 MB) is kept on
this PC, in your own profile; never pictures or layout, and nothing leaves this PC. It is kept in
`%LOCALAPPDATA%\Rock Preview\Content`, beside the name index, never in a roaming profile. Files are read by the app itself, as you (so only what
you may open), never by the Rock Preview Service; while it runs as administrator it reads nothing.
Keys, certificates, password stores, password-manager and browser exports, recovery and backup codes, `.env` files and
app data folders are never read (they are known by their names), files Windows marks "don't index contents" are left
out (their words leave the index as soon as the mark is set), and files encrypted by Windows only if you allow it. Choosing **Search files by name**
again deletes the text index at once; *Also delete my Rock Preview settings and search index* when uninstalling
deletes it too.
`rockpreview-cli` can read the text index (as it reads the name index), and a CSV exported with the **Matching text**
column contains document text.

It connects only to GitHub, for new versions: at most once a day (and when you choose **Help › Check
for Updates**) it asks GitHub's API for the latest release of `RockySharaf/rock-preview`. The request carries
Rock Preview's version number and nothing about you, your PC or your files; GitHub sees it like any web request. When
there is a newer version, the installed copy downloads its installer from the release on GitHub (by itself with **Update
automatically** on, otherwise when you choose **Help › Check for Updates**), and uses it only when its SHA-256 is the one
GitHub gives. Turn the check off in Setup or **Settings › General** and Rock Preview connects to nothing, unless you
choose **Help › Check for Updates**. Setup shows this, with a link to this policy, before it installs anything.

[RShare](#rshare-files-to-and-from-your-phone) is the only thing that lets another device reach Rock Preview, and only while you have
its window open. This PC then answers on its address in your own network (on a port from 48700 to 48719), never on the
internet, and only the first phone that opens the random address in the QR code gets the page. Files go straight between
the two, not encrypted, so use a network you trust. Rock Preview keeps no record of it: not the code, the phone or the
files' names. Closing the window ends it.

Apart from RShare, the Microsoft Store version connects to nothing at all: the Store updates it. Windows keeps the
files it creates in the app's own storage (under `%LOCALAPPDATA%\Packages`) and deletes them when it's uninstalled. On
a PC that also has the GitHub version, the Store version uses that version's settings and index, and they stay. Its instant-indexing helper
(off unless you turn it on) is Rock Preview itself, started with Windows' permission: it answers only your account,
only on this PC, never over the network, returns the same file names, folders, sizes and dates as the service below,
and ends when you exit Rock Preview. It writes nothing, and it stops at once, answering no one, if another program has
taken the name it answers on.

The optional Rock Preview Service runs from `C:\Program Files\Rock Preview Service` (only administrators can change
it). It answers only the Windows accounts that installed it, only on this PC, never over the network. It returns file
names, folders, sizes and dates from local NTFS drives (internal and USB), and never raw disk data or file contents. Uninstalling Rock
Preview removes it.

## Roadmap

- ARM64 builds

Ideas and bug reports are welcome in [Issues](https://github.com/RockySharaf/rock-preview/issues).

## License

Rock Preview is free software, released under the [GNU General Public License v3.0](LICENSE).
Copyright © 2026 Rocky Sharaf.

Rock Preview is an independent project, not made by or affiliated with Microsoft or voidtools; File Explorer
is the file manager built into Windows. Its search syntax is
compatible with the query language popularised by voidtools' *Everything*. Windows' own icons are loaded from your
Windows installation at run time and are not distributed with Rock Preview.
