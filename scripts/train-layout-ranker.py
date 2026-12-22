"""Reproduce DeskBox's pairwise layout prior. Offline, synthetic only.
Run with numpy and scikit-learn. No inference dependency or user data.
"""
import numpy as np
from sklearn.linear_model import LogisticRegression

rng = np.random.default_rng(964)
# Normalized center errors x/y, size errors w/h, neighbor relation
# errors, and displacement from the deterministic layout.
# Synthetic users value different axes differently. This is a design prior,
# not an estimate of real-world accuracy.
def sample(count):
    a, b = rng.beta(1.1, 4, (2, count, 6))
    costs = rng.uniform([3, 3, 1, 1, 3, .2], [8, 8, 4, 4, 9, 1.3], (count, 6))
    costs[rng.random(count) < .25, 2:4] *= 2
    d = a - b
    preferred = (d * costs).sum(1) + rng.logistic(0, .45, count) < 0
    return d, preferred

x, y = sample(24000)
test, labels = sample(6000)
model = LogisticRegression(fit_intercept=False, C=1, max_iter=200).fit(x, y)
print("Synthetic holdout:", model.score(test, labels))
print("Costs:", ", ".join(f"{w:.5f}" for w in -model.coef_[0]))
