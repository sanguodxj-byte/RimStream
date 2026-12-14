import tempfile
import unittest
from pathlib import Path
from xml.etree.ElementTree import fromstring
from scan import folders, files, enabled, version


class WorkshopScanTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()

    def selected(self, active=()):
        return list(folders(self.root, set(active), (1,7,5028)))

    def test_conditionally_empty_is_valid(self):
        (self.root / "LoadFolders.xml").write_text(
            '<loadFolders><v1.7><li IfModActive="Library">1.6</li></v1.7></loadFolders>')
        self.assertEqual(self.selected(), [])
        self.assertEqual(self.selected(["library"]), [self.root/"1.6"])

    def test_version_precedence_and_overlay(self):
        for folder in ("1.6","1.7","1.8","Common",""):
            path = self.root / folder / "Defs" / "Items.xml"
            path.parent.mkdir(parents=True)
            path.write_text("<Defs/>")
        self.assertEqual(self.selected(), [self.root/"1.7",self.root/"Common",self.root])
        self.assertEqual(list(files(self.selected(),"Defs","*.xml")), [self.root/"1.7/Defs/Items.xml"])

    def test_explicit_fallback_and_priority(self):
        (self.root / "LoadFolders.xml").write_text(
            '<loadFolders><v1.6><li>/</li><li>Common</li></v1.6><v1.8><li>Later</li></v1.8></loadFolders>')
        self.assertEqual(self.selected(), [self.root/"Common",self.root])
        self.assertEqual(version("v1.7.5028"),(1,7,5028))

    def test_all_any_and_exclusions(self):
        n = fromstring('<li IfModActive="x,a" IfModActiveAll="A, b" IfModNotActive="c"/>')
        self.assertTrue(enabled(n, {"a","b"}))
        self.assertFalse(enabled(n, {"a"}))
        self.assertFalse(enabled(n, {"a","b","c"}))
        self.assertFalse(enabled(fromstring('<ThingDef MayRequire="a,b"/>'),{"a"}))

    def test_outside_root(self):
        (self.root / "LoadFolders.xml").write_text(
            '<loadFolders><v1.7><li>../other</li></v1.7></loadFolders>')
        with self.assertRaises(ValueError):
            self.selected()


if __name__ == "__main__":
    unittest.main()
