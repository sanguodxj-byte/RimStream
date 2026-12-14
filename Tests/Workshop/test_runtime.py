import unittest
from runtime_inventory import key, pair_inventory, select

class RuntimeTests(unittest.TestCase):
    def setUp(self):
        self.a = dict(packageId="lib", rootDir="D:/ws/13", version="2")
        self.b = dict(self.a, rootDir=r"d:\WS\13\.")
        self.samples = {key("D:/ws/"+x):dict(PackageId="lib",Workshop=x) for x in ("12","13")}

    def test_duplicate_id_uses_loaded_root(self):
        i, pkg, root, _ = next(pair_inventory(["lib"],[self.a],[self.b]))
        self.assertEqual(select(self.samples,pkg,root,"D:/ws"),"13")
        self.assertEqual(select(self.samples,pkg,key("D:/Mods/lib"),"D:/ws"),"")

    def test_unresolved_or_wrong_package(self):
        for pkg, path in [("lib","D:/ws/14"),("other","D:/ws/13")]:
            with self.assertRaises(ValueError):
                select(self.samples,pkg,key(path),"D:/ws")

    def test_disagreement(self):
        for edits in [dict(version="3"),dict(rootDir="D:/ws/12"),dict(loadedInSession=False),dict(packageId="other")]:
            with self.assertRaises(ValueError):
                list(pair_inventory(["lib"],[self.a],[dict(self.b,**edits)]))

    def test_incomplete_and_duplicate(self):
        for profile in [[],["lib","lib"],["lib","other"]]:
            with self.assertRaises(ValueError):
                list(pair_inventory(profile,[self.a],[self.b]))

if __name__ == "__main__":
    unittest.main()
