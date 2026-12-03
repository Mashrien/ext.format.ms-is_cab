"""Basic native ABI I/O for two small disposable cabinets."""
import ctypes as c
import json
from pathlib import Path
import sys
import tempfile


class Plugin:
    def __init__(self, path):
        # Keep the NativeAOT module loaded throughout the host process lifetime.
        self.module = c.CDLL(str(Path(path).resolve()))
        self.call = self.module.mnx_plugin_request
        self.call.argtypes = [c.c_char_p, c.c_int, c.c_void_p, c.c_void_p,
                              c.POINTER(c.c_void_p), c.POINTER(c.c_int)]
        self.release = self.module.mnx_plugin_release
        self.release.argtypes = [c.c_void_p]
        self.release.restype = None
        assert self.module.mnx_plugin_abi_version() == 1

    def request(self, operation, archive, **options):
        message = json.dumps(dict(operation=operation, archivePath=str(archive),
                                  hostVersion="3.0.0", minPluginVersion="1.0.0",
                                  maxPluginVersion="2.0.999", **options)).encode()
        pointer, length = c.c_void_p(), c.c_int()
        assert self.call(message, len(message), None, None, c.byref(pointer), c.byref(length)) == 0
        try:
            response = json.loads(c.string_at(pointer, length.value))
        finally:
            self.release(pointer)
        if response.get("error"):
            raise RuntimeError(f"{operation} {archive.name}: {response['error']}")
        return response


def check(plugin, directory, filename, magic):
    archive = directory / filename
    folder = directory / "input"
    folder.mkdir(exist_ok=True)
    member = folder / "snow_雪.txt"
    member.write_bytes(b"cabinet blocks\n" * 7000)
    plugin.request("create", archive, sources=[str(folder)])
    assert archive.read_bytes()[:4] == magic
    listing = plugin.request("open", archive)["entries"]
    assert any(row["path"] == "input/" + member.name and row["size"] == member.stat().st_size for row in listing)
    result = directory / "extracted.bin"
    key = "input/" + member.name
    def extract():
        plugin.request("extract", archive, outputs=[dict(entryPath=key, destination=str(result))], overwrite=True)
        assert result.read_bytes() == member.read_bytes()
    extract()
    addition = directory / "added.bin"
    addition.write_bytes(b"new member")
    plugin.request("add", archive, sources=[str(addition)])
    member.write_bytes(b"replacement data")
    plugin.request("replace", archive, entryPath=key, sources=[str(member)])
    extract()
    plugin.request("delete", archive, entryPaths=[addition.name])
    assert {e["path"] for e in plugin.request("open", archive)["entries"]} == {"input", key}
    print(filename + ": create, list, extract, add, replace and delete passed")


if __name__ == "__main__":
    plugin = Plugin(sys.argv[1])
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp)
        check(plugin, root, "microsoft.cab", b"MSCF")
        check(plugin, root, "data1.cab", b"ISc(")
