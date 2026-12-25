"""Work on the frames of a recording on several threads: results in order, memory within a budget (0.8.0).

numpy, zlib and hashlib let other threads run while they work, so threads are enough.
"""
from collections import deque
from concurrent.futures import ThreadPoolExecutor
import os

MOST = 6
MEMORY = 3 << 29   # 1.5 GiB for all of them: the game is running as well


def workers(bytes_each, most=MOST):
    """How many threads to use when each may need ``bytes_each`` of memory."""
    return max(1, min(most, (os.cpu_count() or 2) // 2, MEMORY // max(1, bytes_each)))


def in_order(work, items, count):
    """work(item) of every item on ``count`` threads, in the order of the items; an error ends it.

    At most ``count`` items beyond the one asked for are begun. Whoever does not go on to the end closes
    the generator: afterwards no thread is at work any more.
    """
    waiting = deque()
    with ThreadPoolExecutor(count) as pool:
        try:
            for item in items:
                waiting.append(pool.submit(work, item))
                if len(waiting) > count:
                    yield waiting.popleft().result()
            while waiting:
                yield waiting.popleft().result()
        finally:
            for future in waiting:
                future.cancel()
