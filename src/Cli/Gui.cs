// Crease • GPL-3.0-or-later. GTK3 is loaded only for interactive use.
using System.Runtime.InteropServices;
using P = System.IntPtr;
namespace C26Customizer.Cli;

internal static partial class Program
{
    const string Gtk = "libgtk-3.so.0";
    [DllImport(Gtk)] static extern int gtk_init_check(P a, P b);
    [DllImport(Gtk)] static extern P gtk_dialog_new();
    [DllImport(Gtk)] static extern P gtk_dialog_get_content_area(P dialog);
    [DllImport(Gtk)] static extern int gtk_dialog_run(P d);
    [DllImport(Gtk)] static extern void gtk_dialog_response(P d, int response);
    [DllImport(Gtk)] static extern void gtk_widget_show_all(P w);
    [DllImport(Gtk)] static extern void gtk_widget_destroy(P w);
    [DllImport(Gtk)] static extern void gtk_container_add(P w, P child);
    [DllImport(Gtk)] static extern void gtk_container_set_border_width(P w, int width);
    [DllImport(Gtk)] static extern P gtk_box_new(int orientation, int spacing);
    [DllImport(Gtk)] static extern void gtk_box_pack_start(P box, P widget, int expand, int fill, int padding);
    [DllImport(Gtk)] static extern P gtk_label_new(string s);
    [DllImport(Gtk)] static extern void gtk_label_set_text(P l, string s);
    [DllImport(Gtk)] static extern void gtk_label_set_xalign(P l, float a);
    [DllImport(Gtk)] static extern void gtk_label_set_line_wrap(P l, int wrap);
    [DllImport(Gtk)] static extern P gtk_button_new_with_label(string s);
    [DllImport(Gtk)] static extern void gtk_widget_set_name(P w, string s);
    [DllImport(Gtk)] static extern void gtk_window_set_title(P w, string s);
    [DllImport(Gtk)] static extern void gtk_window_set_default_size(P w, int width, int height);
    [DllImport(Gtk)] static extern void gtk_window_set_position(P w, int position);
    [DllImport(Gtk)] static extern P gtk_scrolled_window_new(P a, P b);
    [DllImport(Gtk)] static extern P gtk_file_chooser_native_new(string title, P parent, int action, string ok, string cancel);
    [DllImport(Gtk)] static extern int gtk_native_dialog_run(P d);
    [DllImport(Gtk)] static extern void gtk_native_dialog_destroy(P d);
    [DllImport(Gtk)] static extern P gtk_file_chooser_get_filename(P d);
    [DllImport(Gtk)] static extern int gtk_events_pending();
    [DllImport(Gtk)] static extern int gtk_main_iteration_do(int block);
    [DllImport(Gtk)] static extern P gtk_css_provider_new();
    [DllImport(Gtk)] static extern int gtk_css_provider_load_from_data(P provider, string css, long len, P err);
    [DllImport(Gtk)] static extern void gtk_style_context_add_provider_for_screen(P screen, P p, int priority);
    [DllImport("libgdk-3.so.0")] static extern P gdk_screen_get_default();
    delegate void Click(P w, P data);
    [DllImport("libgobject-2.0.so.0")] static extern ulong g_signal_connect_data(P w, string signal, Click cb, P data, P cleanup, int flags);
    [DllImport("libgobject-2.0.so.0")] static extern void g_object_unref(P obj);
    [DllImport("libglib-2.0.so.0")] static extern void g_free(P p);
    static P active;
    static readonly Click respond = (_, id) => gtk_dialog_response(active, (int)id);
    static P Add(P box, P widget, int grow = 0, string name = "")
    {
        if (name != "") gtk_widget_set_name(widget, name);
        gtk_box_pack_start(box, widget, grow, 1, 0); return widget;
    }
    static P Label(P box, string text, string name = "")
    {
        var l = Add(box, gtk_label_new(text), 0, name);
        gtk_label_set_xalign(l, 0); gtk_label_set_line_wrap(l, 1); return l;
    }
    static void Button(P box, string label, int id, string name = "", int grow = 0)
    {
        var w = Add(box, gtk_button_new_with_label(label), grow, name);
        g_signal_connect_data(w, "clicked", respond, id, 0, 0);
    }
    static P Window(string title, string hint, int height)
    {
        active = gtk_dialog_new(); gtk_window_set_title(active, "Crease  •  Cricket 26");
        gtk_window_set_default_size(active, 870, height); gtk_window_set_position(active, 1);
        P box = Add(gtk_dialog_get_content_area(active), gtk_box_new(1, 12), 1);
        gtk_container_set_border_width(box, 22);
        Label(box, "CREASE     /     CRICKET 26", "brand"); Label(box, title, "heading");
        Label(box, hint, "hint"); return box;
    }
    static int Menu(string title, string hint, IEnumerable<string> options, params string[] actions)
    {
        var box = Window(title, hint, 555);
        var scroll = Add(box, gtk_scrolled_window_new(0, 0), 1);
        var list = gtk_box_new(1, 6); gtk_container_add(scroll, list);
        int id = 100;
        foreach (var s in options) Button(list, s.Length > 78 ? s[..75] + "…" : s, id++, "item");
        if (id == 100) Label(list, "No packs here yet. Browse GameBanana or import a local pack.");
        var row = Add(box, gtk_box_new(0, 8));
        for (int i = 0; i < actions.Length; i++) Button(row, actions[i], i, i == 0 ? "accent" : "", 1);
        gtk_widget_show_all(active);
        int answer = gtk_dialog_run(active); gtk_widget_destroy(active); return answer;
    }
    static string? Choose(bool folder)
    {
        var dialog = gtk_file_chooser_native_new(folder ? "Select Cricket 26 folder" : "Import .zip or .c26pack", 0, folder ? 2 : 0, "Select", "Cancel");
        try
        {
            if (gtk_native_dialog_run(dialog) != -3) return null;
            var p = gtk_file_chooser_get_filename(dialog);
            var s = Marshal.PtrToStringUTF8(p); g_free(p); return s;
        }
        finally { gtk_native_dialog_destroy(dialog); g_object_unref(dialog); }
    }
    static T Work<T>(string message, Func<Task<T>> job)
    {
        Status = message;
        var box = Window("Working…", "Keep Cricket 26 closed until this finishes.", 210);
        var l = Label(box, message);
        gtk_widget_show_all(active);
        var task = Task.Run(job);
        try
        {
            while (!task.IsCompleted)
            {
                gtk_label_set_text(l, Status);
                while (gtk_events_pending() != 0) gtk_main_iteration_do(0);
                Thread.Sleep(60);
            }
            return task.GetAwaiter().GetResult();
        }
        finally { gtk_widget_destroy(active); }
    }
    static bool Confirm(string title, string text)
    {
        var box = Window(title, text, 225);
        var row = Add(box, gtk_box_new(0, 12));
        Button(row, "Cancel", 1, "", 1); Button(row, "Continue", 2, "accent", 1);
        gtk_widget_show_all(active); int a = gtk_dialog_run(active); gtk_widget_destroy(active); return a == 2;
    }
    static string Shop(Game g)
    {
        int page = 1;
        while (true)
        {
            var items = Work("Loading GameBanana…", () => Browse(page));
            int choice = Menu($"GameBanana   /   Page {page}", "Public Extra Cover listings include unsupported packs. Choose DDS textures or Wwise audio. Downloads start disabled.",
                items.Select(x => x.ToString()), "Library", "Previous", "Next");
            if (choice <= 0) return "";
            if (choice == 1) { page = Math.Max(1, page - 1); continue; }
            if (choice == 2) { if (items.Count != 0) page++; continue; }
            var m = items[choice - 100];
            var files = Work("Checking available downloads…", () => Files(m.Id));
            int file = Menu("Choose a download", "https://gamebanana.com/mods/" + m.Id + "   •   Only install mods from authors you trust.",
                files.Select(x => x.ToString()), "Back");
            if (file >= 100) return Work("Downloading…", () => Fetch(g, files[file - 100]));
        }
    }
    static int Gui(string? game)
    {
        if (gtk_init_check(0, 0) == 0) throw new IOException("Open Crease in Desktop Mode or use --help.");
        var css = gtk_css_provider_new();
        gtk_css_provider_load_from_data(css, """
        dialog, viewport {background:#101c26;}
        label {color:#eef5fa;font:16px Sans;}
        #brand {color:#64e1be;font: bold 14px Sans;letter-spacing:2px;}
        #heading {font:bold 28px Sans;}
        #hint {color:#b9cbd7;}
        button {background:#273d4c;border:1px solid #395061;border-radius:10px;padding:10px 16px;min-height:30px;box-shadow:none;}
        button label {font:bold 16px Sans;text-shadow:none;}
        button:hover,button:focus {background:#345569;border-color:#64e1be;}
        #accent {background:#64e1be;}
        #accent label {color:#0b2523;}
        #item {background:#1a2d3b;}
        #item:hover {background:#294c61;}
        """, -1, 0);
        gtk_style_context_add_provider_for_screen(gdk_screen_get_default(), css, 800);
        string notice = "Close Cricket 26 and pause updates before changing mods.";
        while (true)
        {
            try
            {
                if (game == null)
                {
                    var paths = Detect().Distinct().ToArray();
                    if (paths.Length == 1) game = paths[0];
                    else
                    {
                        int i = Menu("Find Cricket 26", "Select the game folder containing data/data-0.blobset.pc.", paths, "Choose folder", "Quit");
                        if (i < 0 || i == 1) return 0;
                        game = i == 0 ? Choose(true) : paths[i - 100]; continue;
                    }
                }
                using var g = new Game(game);
                var ids = g.Installed().ToArray();
                int action = Menu("My mods", g.Root + "\n" + notice, ids.Select(id => (g.On(id) ? "ON     •    " : "OFF   •    ") + id),
                    "GameBanana", "Import", "Restore all", "Game folder", "Quit");
                if (action < 0 || action == 4) return 0;
                if (action == 0) { notice = Shop(g); continue; }
                if (action == 3) { game = Choose(true) ?? game; continue; }
                string cmd = "", arg = "";
                if (action == 1) { arg = Choose(false) ?? ""; if (arg == "") continue; cmd = "install"; }
                if (action == 2) cmd = "restore";
                if (action >= 100)
                {
                    arg = ids[action - 100];
                    int c = Menu("Manage pack", arg + "\nClose Cricket 26 before enabling or disabling.", [g.On(arg) ? "Disable" : "Enable", "Uninstall"], "Back");
                    if (c < 100) continue;
                    cmd = c == 101 ? "uninstall" : g.On(arg) ? "disable" : "enable";
                }
                if (cmd != "install" && !Confirm("Confirm " + cmd, arg + "\nClose Cricket 26 and pause Steam updates. Use mods offline only.")) continue;
                notice = Work("Checking files…", () => g.Run(cmd, arg));
            }
            catch (Exception e)
            {
                if (!Confirm("Could not complete action", e.Message + "\nContinue to return, or cancel to quit.")) return 1;
                notice = "Check your installation and pack format."; game = null;
            }
        }
    }
}
