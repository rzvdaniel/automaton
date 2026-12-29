#!/usr/bin/env python3
import importlib.util
from pathlib import Path
import tempfile
import unittest

spec = importlib.util.spec_from_file_location('side_by_side_from', Path(__file__).resolve().parents[1] / 'ci/side-by-side-from.py')
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)


class SideBySideFromTests(unittest.TestCase):
    def value(self, listed, previous_list=None, previous_value='0.2.290'):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            (root / 'list').write_text(listed)
            if previous_list is not None:
                (root / 'stop-first.txt').write_text(previous_list)
                (root / 'side-by-side-from').write_text(previous_value + '\n')
            return module.side_by_side_from('0.2.300', root / 'list', root)

    def test_a_new_listed_change_makes_this_release_the_oldest(self):
        self.assertEqual(self.value('# note\nA: old\nB: new\n', '# note\nA: old\n'), '0.2.300')

    def test_without_a_new_change_the_previous_value_stays(self):
        self.assertEqual(self.value('# other note\nA: old\n', '# note\nA: old\n'), '0.2.290')
        self.assertEqual(self.value('', 'A: old\n'), '0.2.290')

    def test_a_previous_release_without_the_files_counts_as_unknown(self):
        self.assertEqual(self.value('A: old\n'), '0.2.300')

    def test_a_value_that_is_not_a_version_is_not_passed_on(self):
        for value in ('', 'latest', '0.2.290\n$(id)'):
            self.assertEqual(self.value('A: old\n', 'A: old\n', value), '0.2.300')


if __name__ == '__main__':
    unittest.main()
