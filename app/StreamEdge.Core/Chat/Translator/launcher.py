# SPDX-License-Identifier: GPL-3.0-or-later
"""Runs LibreTranslate for StreamEdge: fetches the languages it's missing,
drops those no longer wanted, then serves on this machine only. Ends when
StreamEdge does, even if that crashes.

launcher.py PORT PARENT_PID LANGUAGES DATA_DIR
Lines starting with "@" are progress, with "!" the reason it gave up."""
import os
import sys
import threading
import time


def die_with(parent):
    if os.name == "nt":
        import ctypes

        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel.OpenProcess.restype = ctypes.c_void_p
        kernel.WaitForSingleObject.argtypes = [ctypes.c_void_p, ctypes.c_uint32]
        handle = kernel.OpenProcess(0x00100000, False, parent)  # SYNCHRONIZE
        if handle:
            kernel.WaitForSingleObject(handle, 0xFFFFFFFF)
    else:
        while os.getppid() == parent:
            time.sleep(1)
    os._exit(0)


def say(line):
    print(line, flush=True)


def fetch_languages(codes):
    from argostranslate import package

    wanted = {(c, "en") for c in codes if c != "en"} | {("en", c) for c in codes if c != "en"}
    have = set()
    for installed in package.get_installed_packages():
        pair = (installed.from_code, installed.to_code)
        if pair in wanted:
            have.add(pair)
        else:
            package.uninstall(installed)
    missing = wanted - have
    if not missing:
        return
    say("@Looking up languages…")
    package.update_package_index()
    for available in package.get_available_packages():
        pair = (available.from_code, available.to_code)
        if pair in missing:
            say(f"@Downloading {available.from_name} to {available.to_name}…")
            available.install()
            missing.discard(pair)
    if missing:
        raise RuntimeError("no model for " + ", ".join(sorted("-".join(p) for p in missing)))


def main():
    port, parent, languages, data = sys.argv[1], int(sys.argv[2]), sys.argv[3], sys.argv[4]
    threading.Thread(target=die_with, args=(parent,), daemon=True).start()
    try:
        import minisbd.models
        from libretranslate.language import iso2model

        # Everything stays in StreamEdge's folder, to go when it's removed.
        minisbd.models.cache_dir = os.path.join(data, "sentences")
        codes = iso2model(languages.split(","))
        fetch_languages(codes)
        minisbd.models.download_models(codes, lambda _: None)
    except Exception as e:
        say(f"!couldn't get the languages: {e}")
        sys.exit(3)
    say("@Starting…")
    sys.argv = ["libretranslate", "--host", "127.0.0.1", "--port", port, "--load-only", languages,
                "--disable-web-ui", "--disable-files-translation"]
    from libretranslate.main import main as serve

    serve()


if __name__ == "__main__":
    main()
