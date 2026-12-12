"""Require all frozen groups to run, including the in-repository A4 control."""

import sys
from collections import Counter
from xml.etree import ElementTree as ET

MINIMUM = {
    "A2CorpusQuestionTests": 17,
    "A3CorpusQuestionTests": 16,
    "A4CorpusQuestionTests": 3,
    "VerifyClaimCorpusTests": 28,
    "ServiceCallEdgeCorpusTests": 5,
}


def verify(rows, report=True):
    groups = Counter()
    outcomes = Counter()
    for row in rows:
        name = row.get("testName", "")
        groups.update(group for group in MINIMUM if f".{group}." in name)
        outcomes[row.get("outcome")] += 1
    if report:
        print("### Frozen corpus tests\n")
        print(f"{sum(outcomes.values())} results, {outcomes['Passed']} passed, "
              f"{outcomes['NotExecuted']} skipped, {outcomes['Failed']} failed.\n")
        for group, expected in MINIMUM.items():
            print(f"- {group} ran {groups[group]} of at least {expected} cases")
    return (all(groups[group] >= count for group, count in MINIMUM.items())
            and set(outcomes) == {"Passed"})


def self_test():
    rows = [{"testName": f"CqrsLens.Tests.{group}.Case{i}", "outcome": "Passed"}
            for group, n in MINIMUM.items() for i in range(n)]
    assert verify(rows, False)
    assert not verify(rows[:-1], False)
    for outcome in ("Failed", "NotExecuted", "Inconclusive"):
        rows[0]["outcome"] = outcome
        assert not verify(rows, False)


if __name__ == "__main__":
    if sys.argv[1] == "--self-test":
        self_test()
    else:
        results = ET.parse(sys.argv[1]).findall("./{*}Results/{*}UnitTestResult")
        sys.exit(0 if verify(results) else 1)
