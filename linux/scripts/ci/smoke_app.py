#!/usr/bin/env python3
"""A small GTK3 window for Benson's CI smoke test: a text field and a Submit button.
On Submit it prints the field's text and exits, so the test can check what Benson typed and pressed."""
import sys

import gi

gi.require_version("Gtk", "3.0")
from gi.repository import GLib, Gtk  # noqa: E402

win = Gtk.Window(title="Benson smoke")
win.set_default_size(460, 170)
win.move(180, 140)
box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=10)
box.set_border_width(18)
entry = Gtk.Entry()
entry.set_placeholder_text("Type here")
button = Gtk.Button(label="Submit")


def submit(*_args):
    print(entry.get_text(), flush=True)
    Gtk.main_quit()


button.connect("clicked", submit)
box.pack_start(Gtk.Label(label="Benson smoke test"), False, False, 0)
box.pack_start(entry, False, False, 0)
box.pack_start(button, False, False, 0)
win.add(box)
win.connect("destroy", Gtk.main_quit)
win.show_all()
entry.grab_focus()
GLib.timeout_add_seconds(150, Gtk.main_quit)
Gtk.main()
sys.exit(0)
