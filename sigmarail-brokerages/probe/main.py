from AlgorithmImports import *


class Probe(QCAlgorithm):
    """Starts in live mode with no securities, so only the brokerage's own calls reach Alpaca."""

    def Initialize(self):
        self.SetBenchmark(lambda time: 0)
        self.Debug("probe: initialized")

    def OnEndOfAlgorithm(self):
        self.Debug("probe: ended")
