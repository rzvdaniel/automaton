import importlib.util
import os
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
spec = importlib.util.spec_from_file_location("rfv", os.path.join(HERE, "return-failed-verification.py"))
rfv = importlib.util.module_from_spec(spec)
spec.loader.exec_module(rfv)


class ReturnCardTests(unittest.TestCase):
    def run_once(self, calls, number):
        rfv.return_card("o/r", number, board="board.sh", runner=calls.append)

    def test_first_failure_moves_to_inbox_then_comments(self):
        calls = []
        self.run_once(calls, 7)
        self.assertEqual(calls[0], ["bash", "board.sh", "move", "o/r", "7", "Inbox", "--add"])
        self.assertEqual(calls[1][:5], ["gh", "issue", "comment", "7", "--repo"])
        self.assertIn("nothing starts by itself", calls[1][-1])
        self.assertIn("issues/7", calls[1][-1])

    def test_repeated_failure_comments_again(self):
        calls = []
        self.run_once(calls, 7)
        self.run_once(calls, 7)
        comments = [c for c in calls if c[0] == "gh"]
        self.assertEqual(len(comments), 2)
        self.assertEqual(calls[2][1], "board.sh")


if __name__ == "__main__":
    unittest.main()
