// Duplicate Finder for Windows - single source file, no dependencies beyond .NET Framework 4
// (already part of Windows 10 and 11).
//
// To build it yourself, open Command Prompt in this folder and run:
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /target:winexe /platform:x64 DuplicateFinder.cs

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("Duplicate Finder")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: TargetFramework(".NETFramework,Version=v4.6.2")]

namespace DuplicateFinder
{
    public class FileEntry
    {
        public string Path;
        public long Size;
        public DateTime ModifiedUtc;
        public bool Ticked;
        public DuplicateGroup Group;
        public string Name { get { return System.IO.Path.GetFileName(Path); } }
        public string Folder { get { return System.IO.Path.GetDirectoryName(Path); } }

        // True when the file on disk is still the one that was scanned.
        public bool IsUnchanged()
        {
            try
            {
                var f = new FileInfo(Path);
                return f.Exists && f.Length == Size && f.LastWriteTimeUtc == ModifiedUtc;
            }
            catch (Exception) { return false; }
        }
    }

    public class DuplicateGroup
    {
        public List<FileEntry> Files = new List<FileEntry>();
        public long Size { get { return Files.Count == 0 ? 0 : Files[0].Size; } }
        public long Wasted { get { return Size * Math.Max(0, Files.Count - 1); } }
        public int Unticked { get { return Files.Count(f => !f.Ticked); } }
    }

    public class ScanOptions
    {
        public List<string> Folders = new List<string>();
        public List<string> Excluded = new List<string>(); // skipped together with everything inside them
        public bool Subfolders = true;
        public bool SkipHidden = true;
        public long MinSize = 1;
        public HashSet<string> Extensions; // null = every type
    }

    public class Scanner
    {
        const int HeadBytes = 64 * 1024;
        readonly ScanOptions opt;
        readonly byte[] buffer = new byte[1024 * 1024];
        readonly List<string> protectedRoots = new List<string>();

        public volatile bool Cancelled;
        public volatile string Stage = "Starting";
        public int FilesSeen;
        public long BytesDone, BytesTotal;
        public List<string> Skipped = new List<string>();

        public Scanner(ScanOptions options)
        {
            opt = options;
            foreach (var id in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
                                       Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData })
            {
                string p = Environment.GetFolderPath(id);
                if (Native.IsWindows && !string.IsNullOrEmpty(p)) protectedRoots.Add(WithSlash(p));
            }
        }

        public static string WithSlash(string p)
        {
            return p.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        }

        // True when dir is root itself or anywhere below it.
        public static bool IsInside(string dir, string root)
        {
            return WithSlash(Path.GetFullPath(dir)).StartsWith(WithSlash(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase);
        }

        bool IsProtected(string dir) { return protectedRoots.Any(r => IsInside(dir, r)); }

        void Check() { if (Cancelled) throw new OperationCanceledException(); }

        public List<DuplicateGroup> Run()
        {
            Stage = "Listing files";
            var bySize = new Dictionary<long, List<FileEntry>>();
            foreach (var f in ListFiles())
            {
                List<FileEntry> l;
                if (!bySize.TryGetValue(f.Size, out l)) bySize[f.Size] = l = new List<FileEntry>();
                l.Add(f);
            }

            // Only files with the same size can match; then compare their first 64 KB; then the whole contents.
            Stage = "Comparing file beginnings";
            var sameSize = bySize.Values.Where(l => l.Count > 1).ToList();
            BytesTotal = sameSize.Sum(l => l.Sum(f => Math.Min(f.Size, HeadBytes)));
            var sameHead = new List<List<FileEntry>>();
            foreach (var l in sameSize) sameHead.AddRange(SplitByHash(l, HeadBytes));

            Stage = "Comparing full contents";
            BytesDone = 0;
            BytesTotal = sameHead.Where(l => l[0].Size > HeadBytes).Sum(l => l.Sum(f => f.Size));
            var result = new List<DuplicateGroup>();
            foreach (var l in sameHead)
            {
                IEnumerable<List<FileEntry>> final = l[0].Size > HeadBytes
                    ? SplitByHash(l, long.MaxValue) : new List<List<FileEntry>> { l };
                foreach (var same in final)
                {
                    var files = DropSameFileOnDisk(same);
                    if (files.Count < 2) continue;
                    var g = new DuplicateGroup();
                    g.Files = files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
                    foreach (var f in g.Files) f.Group = g;
                    result.Add(g);
                }
            }
            return result.OrderByDescending(g => g.Wasted).ToList();
        }

        IEnumerable<FileEntry> ListFiles()
        {
            var seenDirs = new HashSet<string>(Native.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var stack = new Stack<string>(opt.Folders.Select(f => Path.GetFullPath(f)));
            while (stack.Count > 0)
            {
                Check();
                string dir = stack.Pop();
                if (!seenDirs.Add(WithSlash(dir))) continue; // overlapping folders are only read once
                if (opt.Excluded.Any(x => IsInside(dir, x))) continue;
                if (IsProtected(dir)) { Skipped.Add(dir + "  (Windows or program folder)"); continue; }

                var items = new List<FileSystemInfo>();
                try { items.AddRange(new DirectoryInfo(dir).EnumerateFileSystemInfos()); }
                catch (Exception e) { Skipped.Add(dir + "  (" + e.Message.Trim() + ")"); continue; }

                foreach (var item in items)
                {
                    Check();
                    FileEntry entry = null;
                    try
                    {
                        var a = item.Attributes;
                        if (opt.SkipHidden && ((a & (FileAttributes.Hidden | FileAttributes.System)) != 0 || item.Name.StartsWith(".")))
                            continue;
                        bool link = (a & FileAttributes.ReparsePoint) != 0 && Native.IsLink(item.FullName);
                        if ((a & FileAttributes.Directory) != 0)
                        {
                            if (opt.Subfolders && !link &&
                                !item.Name.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) &&
                                !item.Name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase))
                                stack.Push(item.FullName);
                            continue;
                        }
                        if (link) continue;
                        FilesSeen++;
                        var fi = (FileInfo)item;
                        if (fi.Length == 0 || fi.Length < opt.MinSize) continue;
                        if (opt.Extensions != null && !opt.Extensions.Contains(fi.Extension.ToLowerInvariant())) continue;
                        // OFFLINE / RECALL_ON_OPEN / RECALL_ON_DATA_ACCESS: reading would trigger a cloud download.
                        if (((int)a & (0x1000 | 0x40000 | 0x400000)) != 0)
                        {
                            Skipped.Add(fi.FullName + "  (online-only cloud file)");
                            continue;
                        }
                        entry = new FileEntry { Path = fi.FullName, Size = fi.Length, ModifiedUtc = fi.LastWriteTimeUtc };
                    }
                    catch (Exception e) { Skipped.Add(item.Name + " in " + dir + "  (" + e.Message.Trim() + ")"); }
                    if (entry != null) yield return entry;
                }
            }
        }

        List<List<FileEntry>> SplitByHash(List<FileEntry> files, long limit)
        {
            var map = new Dictionary<string, List<FileEntry>>();
            foreach (var f in files)
            {
                Check();
                string h;
                try { h = Hash(f, limit); }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) { Skipped.Add(f.Path + "  (" + e.Message.Trim() + ")"); continue; }
                List<FileEntry> l;
                if (!map.TryGetValue(h, out l)) map[h] = l = new List<FileEntry>();
                l.Add(f);
            }
            return map.Values.Where(l => l.Count > 1).ToList();
        }

        string Hash(FileEntry f, long limit)
        {
            using (var sha = new SHA256CryptoServiceProvider())
            using (var s = new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096))
            {
                long left = Math.Min(limit, f.Size), read = 0;
                while (left > 0)
                {
                    Check();
                    int n = s.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                    if (n == 0) break;
                    sha.TransformBlock(buffer, 0, n, null, 0);
                    left -= n; read += n;
                    Interlocked.Add(ref BytesDone, n);
                }
                if (left > 0 || s.Length != f.Size) throw new IOException("File changed during the scan");
                sha.TransformFinalBlock(buffer, 0, 0);
                return BitConverter.ToString(sha.Hash);
            }
        }

        // Hard links are two names for one file: removing one frees nothing, so list the file once.
        static List<FileEntry> DropSameFileOnDisk(List<FileEntry> files)
        {
            if (!Native.IsWindows) return files;
            var ids = new HashSet<string>();
            return files.Where(f => { string id = Native.FileId(f.Path); return id == null || ids.Add(id); }).ToList();
        }
    }

    public static class Remover
    {
        // Replaceable so the deletion rules can be tested without a Recycle Bin.
        public static Func<IntPtr, string, string> Recycle = Native.Recycle;

        // Returns the files that were removed; reasons for the rest go into problems.
        public static List<FileEntry> Remove(List<DuplicateGroup> groups, IntPtr owner, List<string> problems, Action<int> progress)
        {
            var removed = new List<FileEntry>();
            int done = 0;
            foreach (var g in groups)
            {
                foreach (var f in g.Files.Where(x => x.Ticked).ToList())
                {
                    progress(++done);
                    // Checked for every single file: a copy that is staying must still be there, untouched.
                    if (!g.Files.Any(x => !x.Ticked && x.IsUnchanged()))
                    {
                        problems.Add(f.Path + "  (the copy to keep is missing or has changed)");
                        continue;
                    }
                    if (!f.IsUnchanged())
                    {
                        problems.Add(f.Path + "  (missing or changed since the scan)");
                        continue;
                    }
                    string error;
                    try { error = Recycle(owner, f.Path); }
                    catch (Exception e) { error = e.Message; }
                    if (error == null) removed.Add(f); else problems.Add(f.Path + "  (" + error + ")");
                }
            }
            return removed;
        }
    }

    public static class Native
    {
        public static readonly bool IsWindows = Environment.OSVersion.Platform == PlatformID.Win32NT;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd;
            public uint wFunc;
            [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
            [MarshalAs(UnmanagedType.LPWStr)] public string pTo;
            public ushort fFlags;
            [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpszProgressTitle;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WIN32_FIND_DATA
        {
            public uint dwFileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME c, a, w;
            public uint sizeHigh, sizeLow, dwReserved0, dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternate;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BY_HANDLE_FILE_INFORMATION
        {
            public uint attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME c, a, w;
            public uint volume, sizeHigh, sizeLow, links, indexHigh, indexLow;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
        static extern int SHFileOperation(ref SHFILEOPSTRUCT op);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "FindFirstFileW", SetLastError = true)]
        static extern IntPtr FindFirstFile(string name, out WIN32_FIND_DATA data);
        [DllImport("kernel32.dll")]
        static extern bool FindClose(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle h, out BY_HANDLE_FILE_INFORMATION info);
        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        // Shortcuts to other places (symlinks, junctions) are not followed; OneDrive folders are not links.
        public static bool IsLink(string path)
        {
            if (!IsWindows) return true;
            WIN32_FIND_DATA d;
            IntPtr h = FindFirstFile(path, out d);
            if (h == new IntPtr(-1)) return true;
            FindClose(h);
            return (d.dwReserved0 & 0x20000000) != 0;
        }

        public static string FileId(string path)
        {
            try
            {
                using (var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    BY_HANDLE_FILE_INFORMATION i;
                    if (!GetFileInformationByHandle(s.SafeFileHandle, out i) || (i.indexHigh == 0 && i.indexLow == 0)) return null;
                    return i.volume + ":" + i.indexHigh + ":" + i.indexLow;
                }
            }
            catch (Exception) { return null; }
        }

        // Returns null on success, otherwise the reason. Never deletes permanently without Windows asking first.
        public static string Recycle(IntPtr owner, string path)
        {
            if (!IsWindows) return "The Recycle Bin needs Windows";
            if (IntPtr.Size != 8) return "This app needs 64-bit Windows";
            if (path.Length >= 260) return "path is too long for the Recycle Bin";
            var op = new SHFILEOPSTRUCT();
            op.hwnd = owner;
            op.wFunc = 3; // FO_DELETE
            op.pFrom = path + "\0\0";
            // ALLOWUNDO | NOCONFIRMATION | SILENT | NOERRORUI | WANTNUKEWARNING
            op.fFlags = 0x0040 | 0x0010 | 0x0004 | 0x0400 | 0x4000;
            int r = SHFileOperation(ref op);
            if (op.fAnyOperationsAborted) return "cancelled";
            if (r != 0 || File.Exists(path)) return "Windows could not move it; it may be open or protected";
            return null;
        }
    }

    public class MainForm : Form
    {
        static readonly Color Ink = Color.FromArgb(32, 36, 42), Muted = Color.FromArgb(96, 104, 114),
            Accent = Color.FromArgb(15, 98, 140), Danger = Color.FromArgb(176, 42, 42),
            HeaderBack = Color.FromArgb(230, 236, 241), TickedBack = Color.FromArgb(253, 236, 234);

        class Choice<T> { public string Text; public T Value; public override string ToString() { return Text; } }

        readonly ListBox folders = new ListBox(), excluded = new ListBox();
        readonly Button add = new Button(), removeFolder = new Button(), addExcluded = new Button(), removeExcluded = new Button(), scan = new Button(), del = new Button(), pick = new Button(), clear = new Button();
        readonly CheckBox subfolders = new CheckBox(), hidden = new CheckBox();
        readonly ComboBox minSize = new ComboBox(), types = new ComboBox();
        readonly DataGridView grid = new DataGridView();
        readonly Label status = new Label(), selection = new Label();
        readonly LinkLabel skippedLink = new LinkLabel();
        readonly ProgressBar bar = new ProgressBar();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly ContextMenuStrip pickMenu = new ContextMenuStrip(), rowMenu = new ContextMenuStrip();
        readonly Font bold;

        List<DuplicateGroup> groups = new List<DuplicateGroup>();
        readonly List<object> rows = new List<object>(); // DuplicateGroup = heading, FileEntry = file
        List<string> skipped = new List<string>();
        Scanner scanner;
        bool deleting;

        public MainForm()
        {
            Text = "Duplicate Finder";
            Font = new Font("Segoe UI", 9f);
            bold = new Font(Font, FontStyle.Bold);
            ForeColor = Ink;
            BackColor = Color.White;
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(1040, 680);
            MinimumSize = new Size(820, 520);
            StartPosition = FormStartPosition.CenterScreen;

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(12) };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            // Folders to search, and folders to leave out
            var top = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 4, RowCount = 2, Margin = Padding.Empty };
            for (int i = 0; i < 2; i++)
            {
                top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
                top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            }
            Setup(add, "Add...", null);
            Setup(removeFolder, "Remove", null);
            Setup(addExcluded, "Add...", null);
            Setup(removeExcluded, "Remove", null);
            FolderList(top, 0, "Folders to search", folders, add, removeFolder);
            FolderList(top, 2, "Folders to exclude (with everything inside)", excluded, addExcluded, removeExcluded);
            root.Controls.Add(top, 0, 0);

            // Options
            var opts = Flow(FlowDirection.LeftToRight);
            opts.Controls.Add(Caption("File types"));
            types.DropDownStyle = ComboBoxStyle.DropDownList;
            types.Width = 120;
            types.Items.Add(Type("All files", null));
            types.Items.Add(Type("Pictures", ".jpg .jpeg .png .gif .bmp .tif .tiff .webp .heic .svg .psd .raw .cr2 .nef .arw .dng"));
            types.Items.Add(Type("Videos", ".mp4 .mov .avi .mkv .wmv .webm .m4v .mpg .mpeg .3gp"));
            types.Items.Add(Type("Music and audio", ".mp3 .wav .flac .m4a .aac .ogg .wma .opus"));
            types.Items.Add(Type("Documents", ".pdf .doc .docx .xls .xlsx .ppt .pptx .txt .rtf .md .csv .odt .ods .odp .tex .epub"));
            types.Items.Add(Type("Archives", ".zip .rar .7z .tar .gz .bz2 .xz .iso"));
            types.SelectedIndex = 0;
            opts.Controls.Add(types);
            opts.Controls.Add(Caption("Minimum size"));
            minSize.DropDownStyle = ComboBoxStyle.DropDownList;
            minSize.Width = 90;
            minSize.Items.Add(new Choice<long> { Text = "Any", Value = 1 });
            minSize.Items.Add(new Choice<long> { Text = "100 KB", Value = 100L << 10 });
            minSize.Items.Add(new Choice<long> { Text = "1 MB", Value = 1L << 20 });
            minSize.Items.Add(new Choice<long> { Text = "10 MB", Value = 10L << 20 });
            minSize.Items.Add(new Choice<long> { Text = "100 MB", Value = 100L << 20 });
            minSize.SelectedIndex = 0;
            opts.Controls.Add(minSize);
            Tick(subfolders, "Include subfolders");
            Tick(hidden, "Skip hidden and system files");
            opts.Controls.Add(subfolders);
            opts.Controls.Add(hidden);
            Setup(scan, "Find duplicates", Accent);
            scan.Margin = new Padding(12, 3, 3, 3);
            opts.Controls.Add(scan);
            root.Controls.Add(opts, 0, 1);

            // Status
            var stat = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, RowCount = 1, Margin = new Padding(0, 4, 0, 4) };
            stat.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            stat.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            stat.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            status.Dock = DockStyle.Fill;
            status.AutoEllipsis = true;
            status.TextAlign = ContentAlignment.MiddleLeft;
            status.Text = "Add one or more folders, or drag them in, then choose Find duplicates.";
            skippedLink.AutoSize = true;
            skippedLink.LinkColor = Accent;
            skippedLink.Anchor = AnchorStyles.Right;
            skippedLink.Visible = false;
            bar.Width = 220;
            bar.Height = 16;
            bar.Anchor = AnchorStyles.Right;
            bar.Visible = false;
            stat.Controls.Add(status, 0, 0);
            stat.Controls.Add(skippedLink, 1, 0);
            stat.Controls.Add(bar, 2, 0);
            root.Controls.Add(stat, 0, 2);

            SetupGrid();
            root.Controls.Add(grid, 0, 3);

            // Actions
            var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 4, RowCount = 1, Margin = new Padding(0, 8, 0, 0) };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Setup(pick, "Tick for me...", null);
            Setup(clear, "Clear ticks", null);
            Setup(del, "Move to Recycle Bin", Danger);
            selection.Dock = DockStyle.Fill;
            selection.TextAlign = ContentAlignment.MiddleRight;
            selection.ForeColor = Muted;
            bottom.Controls.Add(pick, 0, 0);
            bottom.Controls.Add(clear, 1, 0);
            bottom.Controls.Add(selection, 2, 0);
            bottom.Controls.Add(del, 3, 0);
            root.Controls.Add(bottom, 0, 4);

            pickMenu.Items.Add("Keep the newest copy", null, (s, e) => TickAllBut(g => g.Files.OrderByDescending(f => f.ModifiedUtc).First()));
            pickMenu.Items.Add("Keep the oldest copy", null, (s, e) => TickAllBut(g => g.Files.OrderBy(f => f.ModifiedUtc).First()));
            pickMenu.Items.Add("Keep the copy with the shortest path", null, (s, e) => TickAllBut(g => g.Files.OrderBy(f => f.Path.Length).First()));

            rowMenu.Items.Add("Open file", null, (s, e) => Open(CurrentFile()));
            rowMenu.Items.Add("Show in File Explorer", null, (s, e) => Reveal(CurrentFile()));
            rowMenu.Items.Add(new ToolStripSeparator());
            rowMenu.Items.Add("Keep only this copy", null, (s, e) => KeepOnly(CurrentFile()));
            rowMenu.Items.Add("Tick every duplicate in this folder", null, (s, e) => TickFolder(CurrentFile()));
            rowMenu.Items.Add(new ToolStripSeparator());
            rowMenu.Items.Add("Exclude this folder", null, (s, e) => { var f = CurrentFile(); if (f != null) ExcludeFromResults(f.Folder); });

            add.Click += (s, e) => PickFolder(folders, "Choose a folder to search for duplicates");
            addExcluded.Click += (s, e) => PickFolder(excluded, "Choose a folder to leave out of the search");
            removeFolder.Click += (s, e) => RemoveSelected(folders);
            removeExcluded.Click += (s, e) => RemoveSelected(excluded);
            folders.SelectedIndexChanged += (s, e) => UpdateButtons();
            excluded.SelectedIndexChanged += (s, e) => UpdateButtons();
            scan.Click += (s, e) => { if (scanner != null) scanner.Cancelled = true; else StartScan(); };
            pick.Click += (s, e) => pickMenu.Show(pick, new Point(0, pick.Height));
            clear.Click += (s, e) => { foreach (var g in groups) foreach (var f in g.Files) f.Ticked = false; TicksChanged(); };
            del.Click += (s, e) => ConfirmAndDelete();
            skippedLink.LinkClicked += (s, e) => ShowList("Skipped during the scan", skipped);
            timer.Interval = 150;
            timer.Tick += (s, e) => ShowProgress();

            AcceptFolders(this, folders);
            AcceptFolders(excluded, excluded);
            FormClosing += (s, e) =>
            {
                if (deleting) e.Cancel = true; // let the current clean-up finish
                else if (scanner != null) scanner.Cancelled = true;
            };
            UpdateButtons();
        }

        bool Busy { get { return scanner != null || deleting; } }

        // ---- building helpers ----
        static Choice<string> Type(string text, string ext) { return new Choice<string> { Text = text, Value = ext }; }
        static FlowLayoutPanel Flow(FlowDirection d)
        {
            return new FlowLayoutPanel { FlowDirection = d, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill, Margin = Padding.Empty };
        }
        static Label Caption(string t) { return new Label { Text = t, AutoSize = true, Margin = new Padding(6, 9, 0, 0), ForeColor = Muted }; }
        static void Tick(CheckBox c, string t) { c.Text = t; c.AutoSize = true; c.Checked = true; c.Margin = new Padding(12, 7, 0, 0); }
        static void Setup(Button b, string text, Color? fill)
        {
            b.Text = text;
            b.AutoSize = true;
            b.MinimumSize = new Size(110, 30);
            b.Padding = new Padding(8, 0, 8, 0);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = fill ?? Color.FromArgb(176, 184, 192);
            b.Tag = fill;
            Restyle(b);
            b.EnabledChanged += (s, e) => Restyle(b);
        }
        static void Restyle(Button b)
        {
            var fill = (Color?)b.Tag;
            b.BackColor = fill.HasValue ? (b.Enabled ? fill.Value : Color.FromArgb(214, 219, 224)) : Color.White;
            b.ForeColor = fill.HasValue ? Color.White : Ink;
            b.FlatAppearance.BorderColor = fill.HasValue && b.Enabled ? fill.Value : Color.FromArgb(190, 197, 204);
        }

        static void FolderList(TableLayoutPanel host, int column, string title, ListBox list, Button addTo, Button removeFrom)
        {
            var caption = Caption(title);
            caption.Margin = new Padding(0, 0, 0, 2);
            list.Dock = DockStyle.Fill;
            list.IntegralHeight = false;
            list.Height = 76;
            list.SelectionMode = SelectionMode.MultiExtended;
            list.HorizontalScrollbar = true;
            var side = Flow(FlowDirection.TopDown);
            if (column == 0) side.Margin = new Padding(0, 0, 12, 0);
            addTo.MinimumSize = removeFrom.MinimumSize = new Size(80, 30);
            side.Controls.Add(addTo);
            side.Controls.Add(removeFrom);
            host.Controls.Add(caption, column, 0);
            host.Controls.Add(list, column, 1);
            host.Controls.Add(side, column + 1, 1);
        }

        void SetupGrid()
        {
            grid.Dock = DockStyle.Fill;
            grid.VirtualMode = true;
            grid.ReadOnly = true;
            grid.AllowUserToAddRows = grid.AllowUserToDeleteRows = grid.AllowUserToResizeRows = false;
            grid.RowHeadersVisible = false;
            grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.BackgroundColor = Color.White;
            grid.BorderStyle = BorderStyle.FixedSingle;
            grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
            grid.GridColor = Color.FromArgb(232, 236, 240);
            grid.EnableHeadersVisualStyles = false;
            grid.ColumnHeadersDefaultCellStyle.BackColor = Color.White;
            grid.ColumnHeadersDefaultCellStyle.ForeColor = Muted;
            grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
            grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(207, 226, 238);
            grid.DefaultCellStyle.SelectionForeColor = Ink;
            grid.RowTemplate.Height = Font.Height + 10;
            typeof(DataGridView).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(grid, true, null);

            grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Delete", Width = 56, Resizable = DataGridViewTriState.False });
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Name", Width = 270 });
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Folder", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, MinimumWidth = 150 });
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Modified", Width = 140 });
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Size", Width = 90 });
            grid.Columns[4].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
            foreach (DataGridViewColumn c in grid.Columns) c.SortMode = DataGridViewColumnSortMode.NotSortable;

            grid.CellValueNeeded += (s, e) =>
            {
                var f = FileAt(e.RowIndex);
                if (f == null) { if (e.ColumnIndex == 0) e.Value = false; else e.Value = ""; return; }
                switch (e.ColumnIndex)
                {
                    case 0: e.Value = f.Ticked; break;
                    case 1: e.Value = f.Name; break;
                    case 2: e.Value = f.Folder; break;
                    case 3: e.Value = f.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"); break;
                    case 4: e.Value = Human(f.Size); break;
                }
            };
            grid.CellFormatting += (s, e) => { var f = FileAt(e.RowIndex); if (f != null && f.Ticked) e.CellStyle.BackColor = TickedBack; };
            grid.CellToolTipTextNeeded += (s, e) => { var f = FileAt(e.RowIndex); if (f != null) e.ToolTipText = f.Path; };
            grid.RowPrePaint += (s, e) =>
            {
                if (e.RowIndex < 0 || e.RowIndex >= rows.Count) return;
                var g = rows[e.RowIndex] as DuplicateGroup;
                if (g == null) return;
                using (var b = new SolidBrush(HeaderBack)) e.Graphics.FillRectangle(b, e.RowBounds);
                var r = new Rectangle(e.RowBounds.X + 8, e.RowBounds.Y, grid.ClientSize.Width - 16, e.RowBounds.Height);
                TextRenderer.DrawText(e.Graphics, string.Format("{0} identical files, {1} each. Keeping one frees {2}.", g.Files.Count, Human(g.Size), Human(g.Wasted)),
                    bold, r, Ink, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                e.Handled = true;
            };
            grid.CellMouseClick += (s, e) => { if (e.Button == MouseButtons.Left && e.ColumnIndex == 0) Toggle(FileAt(e.RowIndex)); };
            grid.CellMouseDown += (s, e) =>
            {
                if (e.Button != MouseButtons.Right || FileAt(e.RowIndex) == null || Busy) return;
                grid.ClearSelection();
                grid.CurrentCell = grid.Rows[e.RowIndex].Cells[1];
                grid.Rows[e.RowIndex].Selected = true;
                rowMenu.Show(Cursor.Position);
            };
            grid.CellMouseDoubleClick += (s, e) => { if (e.Button == MouseButtons.Left && e.ColumnIndex > 0) Open(FileAt(e.RowIndex)); };
            grid.KeyDown += (s, e) =>
            {
                if (e.KeyCode != Keys.Space || Busy) return;
                e.Handled = true;
                var sel = grid.SelectedRows.Cast<DataGridViewRow>().Select(r => FileAt(r.Index)).Where(f => f != null).ToList();
                if (sel.Count == 0) return;
                bool on = sel.Any(f => !f.Ticked);
                int refused = 0;
                foreach (var f in sel) if (!SetTick(f, on)) refused++;
                TicksChanged();
                if (refused > 0) status.Text = "One copy in each set has to stay, so some files were left unticked.";
            };
        }

        // ---- folders ----
        void PickFolder(ListBox list, string prompt)
        {
            using (var d = new FolderBrowserDialog { Description = prompt, ShowNewFolderButton = false })
                if (d.ShowDialog(this) == DialogResult.OK) AddTo(list, d.SelectedPath);
        }

        // Folders dropped on target are added to list.
        void AcceptFolders(Control target, ListBox list)
        {
            target.AllowDrop = true;
            target.DragEnter += (s, e) => { if (e.Data.GetDataPresent(DataFormats.FileDrop) && !Busy) e.Effect = DragDropEffects.Copy; };
            target.DragDrop += (s, e) =>
            {
                if (Busy) return;
                foreach (var p in (string[])e.Data.GetData(DataFormats.FileDrop)) if (Directory.Exists(p)) AddTo(list, p);
            };
        }

        void AddTo(ListBox list, string p)
        {
            if (!list.Items.Cast<string>().Any(x => x.Equals(p, StringComparison.OrdinalIgnoreCase))) list.Items.Add(p);
            UpdateButtons();
        }

        void RemoveSelected(ListBox list)
        {
            foreach (var i in list.SelectedItems.Cast<object>().ToList()) list.Items.Remove(i);
            UpdateButtons();
        }

        public void AddFolder(string p) { AddTo(folders, p); }
        public void AddExcluded(string p) { AddTo(excluded, p); }

        // Takes a folder out of the current results without a new scan.
        public void ExcludeFromResults(string dir)
        {
            AddTo(excluded, dir);
            SetResults(WithoutFolder(groups, dir));
            status.Text = "Excluded " + dir + " from these results and from the next scan.";
        }

        public static List<DuplicateGroup> WithoutFolder(List<DuplicateGroup> groups, string dir)
        {
            foreach (var g in groups)
            {
                if (g.Files.RemoveAll(f => Scanner.IsInside(f.Folder, dir)) == 0) continue;
                // The copy being kept may have just left the list, so start this set's choice again.
                if (g.Unticked == 0) foreach (var f in g.Files) f.Ticked = false;
            }
            return groups.Where(g => g.Files.Count > 1).ToList();
        }

        // ---- scanning ----
        public void StartScan()
        {
            var skip = excluded.Items.Cast<string>().ToList();
            if (folders.Items.Cast<string>().All(f => skip.Any(x => Scanner.IsInside(f, x))))
            {
                status.Text = "Every folder to search is also excluded. Remove one from the exclude list first.";
                return;
            }
            if (groups.Any(g => g.Files.Any(f => f.Ticked)) &&
                MessageBox.Show(this, "A new scan clears the current results and ticks. Continue?", Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;

            var o = new ScanOptions
            {
                Folders = folders.Items.Cast<string>().ToList(),
                Excluded = skip,
                Subfolders = subfolders.Checked,
                SkipHidden = hidden.Checked,
                MinSize = ((Choice<long>)minSize.SelectedItem).Value
            };
            string ext = ((Choice<string>)types.SelectedItem).Value;
            if (ext != null) o.Extensions = new HashSet<string>(ext.Split(' '));

            SetResults(new List<DuplicateGroup>());
            skippedLink.Visible = false;
            var sc = scanner = new Scanner(o);
            UpdateButtons();
            timer.Start();
            var t = new Thread(() =>
            {
                List<DuplicateGroup> found = null;
                Exception error = null;
                try { found = sc.Run(); }
                catch (OperationCanceledException) { }
                catch (Exception e) { error = e; }
                Post(() => ScanDone(sc, found, error));
            });
            t.IsBackground = true;
            t.Start();
        }

        void Post(Action a)
        {
            try { BeginInvoke(a); }
            catch (InvalidOperationException) { } // window already closed
        }

        void ShowProgress()
        {
            var sc = scanner;
            if (sc == null) return;
            bar.Visible = true;
            long total = Interlocked.Read(ref sc.BytesTotal), done = Interlocked.Read(ref sc.BytesDone);
            bool listing = total == 0;
            bar.Style = listing ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
            if (!listing) bar.Value = (int)Math.Max(0, Math.Min(100, done * 100.0 / total));
            status.Text = listing ? string.Format("{0}: {1:N0} found", sc.Stage, sc.FilesSeen)
                                  : string.Format("{0}: {1} of {2}", sc.Stage, Human(done), Human(total));
        }

        void ScanDone(Scanner sc, List<DuplicateGroup> found, Exception error)
        {
            timer.Stop();
            scanner = null;
            bar.Visible = false;
            skipped = sc.Skipped;
            skippedLink.Text = string.Format("{0:N0} skipped", skipped.Count);
            skippedLink.Visible = skipped.Count > 0;
            if (error != null) status.Text = "The scan stopped: " + error.Message;
            else if (found == null) status.Text = "Scan cancelled.";
            else
            {
                SetResults(found);
                status.Text = found.Count == 0
                    ? string.Format("No duplicates among {0:N0} files.", sc.FilesSeen)
                    : string.Format("{0:N0} sets of duplicates among {1:N0} files. Removing the extra copies frees {2}.", found.Count, sc.FilesSeen, Human(found.Sum(g => g.Wasted)));
            }
            UpdateButtons();
        }

        void SetResults(List<DuplicateGroup> g)
        {
            groups = g;
            rows.Clear();
            foreach (var x in groups) { rows.Add(x); rows.AddRange(x.Files); }
            grid.RowCount = 0;
            grid.RowCount = rows.Count;
            if (rows.Count > 0) grid.ClearSelection();
            TicksChanged();
        }

        // ---- ticking ----
        FileEntry FileAt(int row) { return row >= 0 && row < rows.Count ? rows[row] as FileEntry : null; }
        FileEntry CurrentFile() { return grid.CurrentCell == null ? null : FileAt(grid.CurrentCell.RowIndex); }

        // Refuses to tick the last remaining copy in a set.
        public static bool SetTick(FileEntry f, bool on)
        {
            if (on && !f.Ticked && f.Group.Unticked <= 1) return false;
            f.Ticked = on;
            return true;
        }

        void Toggle(FileEntry f)
        {
            if (f == null || Busy) return;
            bool ok = SetTick(f, !f.Ticked);
            TicksChanged();
            if (!ok) status.Text = "One copy has to stay. Untick another copy in this set first.";
        }

        public void TickAllBut(Func<DuplicateGroup, FileEntry> keep)
        {
            foreach (var g in groups)
            {
                var k = keep(g);
                foreach (var f in g.Files) f.Ticked = f != k;
            }
            TicksChanged();
        }

        void KeepOnly(FileEntry f)
        {
            if (f == null) return;
            foreach (var x in f.Group.Files) x.Ticked = x != f;
            TicksChanged();
        }

        void TickFolder(FileEntry f)
        {
            if (f == null) return;
            foreach (var g in groups)
                foreach (var x in g.Files)
                    if (x.Folder.Equals(f.Folder, StringComparison.OrdinalIgnoreCase)) SetTick(x, true);
            TicksChanged();
        }

        void TicksChanged()
        {
            var t = groups.SelectMany(g => g.Files).Where(f => f.Ticked).ToList();
            selection.Text = t.Count == 0 ? "Nothing ticked" : string.Format("{0:N0} ticked, {1}", t.Count, Human(t.Sum(f => f.Size)));
            grid.Invalidate();
            UpdateButtons();
        }

        void UpdateButtons()
        {
            bool idle = !Busy;
            add.Enabled = folders.Enabled = addExcluded.Enabled = excluded.Enabled = types.Enabled = minSize.Enabled = subfolders.Enabled = hidden.Enabled = idle;
            removeFolder.Enabled = idle && folders.SelectedItems.Count > 0;
            removeExcluded.Enabled = idle && excluded.SelectedItems.Count > 0;
            scan.Text = scanner != null ? "Cancel" : "Find duplicates";
            scan.Enabled = !deleting && (scanner != null || folders.Items.Count > 0);
            pick.Enabled = idle && groups.Count > 0;
            clear.Enabled = del.Enabled = idle && groups.Any(g => g.Files.Any(f => f.Ticked));
        }

        // ---- deleting ----
        void ConfirmAndDelete()
        {
            var t = groups.SelectMany(g => g.Files).Where(f => f.Ticked).ToList();
            if (t.Count == 0 || Busy) return;
            string q = string.Format("Move {0:N0} {1} ({2}) to the Recycle Bin?\n\nAt least one copy of each file stays where it is.",
                t.Count, t.Count == 1 ? "file" : "files", Human(t.Sum(f => f.Size)));
            if (MessageBox.Show(this, q, Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.OK) DeleteTicked();
        }

        public void DeleteTicked()
        {
            var work = groups.Where(g => g.Files.Any(f => f.Ticked)).ToList();
            int total = work.Sum(g => g.Files.Count(f => f.Ticked));
            var problems = new List<string>();
            IntPtr owner = Handle;
            deleting = true;
            bar.Style = ProgressBarStyle.Continuous;
            bar.Value = 0;
            bar.Visible = true;
            UpdateButtons();
            var th = new Thread(() =>
            {
                List<FileEntry> removed = new List<FileEntry>();
                try
                {
                    removed = Remover.Remove(work, owner, problems, n => Post(() =>
                    {
                        bar.Value = (int)(n * 100L / total);
                        status.Text = string.Format("Moving {0:N0} of {1:N0} to the Recycle Bin", n, total);
                    }));
                }
                catch (Exception e) { problems.Add(e.Message); }
                Post(() => DeleteDone(removed, problems));
            });
            th.SetApartmentState(ApartmentState.STA);
            th.Start();
        }

        void DeleteDone(List<FileEntry> removed, List<string> problems)
        {
            deleting = false;
            bar.Visible = false;
            foreach (var f in removed) f.Group.Files.Remove(f);
            int top = grid.RowCount > 0 ? grid.FirstDisplayedScrollingRowIndex : 0;
            SetResults(groups.Where(g => g.Files.Count > 1).ToList());
            if (grid.RowCount > 0) grid.FirstDisplayedScrollingRowIndex = Math.Max(0, Math.Min(top, grid.RowCount - 1));
            status.Text = string.Format("Moved {0:N0} {1} to the Recycle Bin ({2}).", removed.Count, removed.Count == 1 ? "file" : "files", Human(removed.Sum(f => f.Size)));
            if (problems.Count > 0)
            {
                status.Text += string.Format(" {0:N0} left in place.", problems.Count);
                ShowList("Left in place", problems);
            }
        }

        // ---- misc ----
        void Open(FileEntry f) { if (f != null) Launch(f.Path, null); }
        void Reveal(FileEntry f) { if (f != null) Launch("explorer.exe", "/select,\"" + f.Path + "\""); }
        void Launch(string file, string args)
        {
            try { Process.Start(new ProcessStartInfo(file, args ?? "") { UseShellExecute = true }); }
            catch (Exception e) { status.Text = "Could not open it: " + e.Message; }
        }

        void ShowList(string title, List<string> lines)
        {
            using (var d = new Form { Text = title, Font = Font, StartPosition = FormStartPosition.CenterParent, Size = new Size(Width * 3 / 4, Height / 2), ShowIcon = false, MinimizeBox = false, ShowInTaskbar = false })
            {
                var box = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, BackColor = Color.White };
                box.Text = string.Join(Environment.NewLine, lines.ToArray());
                box.Select(0, 0);
                d.Controls.Add(box);
                d.ShowDialog(this);
            }
        }

        public static string Human(long b)
        {
            string[] u = { "bytes", "KB", "MB", "GB", "TB" };
            double v = b;
            int i = 0;
            while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            return v.ToString(i == 0 || v >= 100 ? "N0" : "N1") + " " + u[i];
        }

        [STAThread]
        public static void Main()
        {
            if (Native.IsWindows) Native.SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}
