using System;
using System.Linq;
using cAlgo.API;
using cAlgo.API.Indicators;

namespace cAlgo.Robots
{
    [Robot(TimeZone = TimeZones.ArabicStandardTime, AccessRights = AccessRights.None)]
    public class CustomGoldScalperPro_v2_Pro : Robot
    {
        [Parameter("Base Lots", DefaultValue = 0.01, MinValue = 0.01)]
        public double BaseLots { get; set; }

        [Parameter("Max Concurrent Trades", DefaultValue = 100, MinValue = 1)]
        public int MaxTrendTrades { get; set; }

        [Parameter("Single Trade TP ($)", DefaultValue = 2.00)]
        public double SingleTP { get; set; }

        [Parameter("Basket Trail Start ($)", DefaultValue = 25.00)]
        public double BasketTrailStart { get; set; }

        [Parameter("Basket Trail Keep %", DefaultValue = 70.0)]
        public double BasketTrailKeepPct { get; set; }

        [Parameter("Reverse Trigger Loss ($)", DefaultValue = 2.00)]
        public double ReverseTriggerLoss { get; set; }

        [Parameter("Basket Recovery TP ($)", DefaultValue = 1.50)]
        public double BasketRecoveryTP { get; set; }

        [Parameter("Max Hedge Steps", DefaultValue = 4, MinValue = 1)]
        public int MaxHedgeSteps { get; set; }

        [Parameter("Emergency Max Loss ($)", DefaultValue = 20.00)]
        public double EmergencyMaxLoss { get; set; }

        [Parameter("Min ADX (No Chop)", DefaultValue = 18.0)]
        public double MinAdx { get; set; }

        [Parameter("Max Spread (Pips)", DefaultValue = 3.5)]
        public double MaxSpread { get; set; }

        [Parameter("Start Hour", DefaultValue = 3)]
        public int StartHour { get; set; }

        [Parameter("End Hour", DefaultValue = 17)]
        public int EndHour { get; set; }

        private ExponentialMovingAverage _ema1, _ema5;
        private RelativeStrengthIndex _rsi1;
        private DirectionalMovementSystem _adx1;
        private const string TrendTag = "V2P_Trend", HedgeTag = "V2P_Hedge";
        private DateTime _lastTime = DateTime.MinValue;
        private double _peakBasketProfit = 0;

        protected override void OnStart()
        {
            var m5 = MarketData.GetBars(TimeFrame.Minute5);
            _ema1 = Indicators.ExponentialMovingAverage(Bars.ClosePrices, 9);
            _ema5 = Indicators.ExponentialMovingAverage(m5.ClosePrices, 20);
            _rsi1 = Indicators.RelativeStrengthIndex(Bars.ClosePrices, 14);
            _adx1 = Indicators.DirectionalMovementSystem(14);
        }

        protected override void OnTick()
        {
            var trendPos = Positions.Where(p => p.Label == TrendTag).ToArray();
            var hedgePos = Positions.Where(p => p.Label == HedgeTag).OrderBy(p => p.EntryTime).ToArray();
            var allPos = trendPos.Concat(hedgePos).ToArray();

            if (allPos.Length == 0)
            {
                _peakBasketProfit = 0;
            }
            else
            {
                ManageAllPositions(trendPos, hedgePos, allPos);
            }

            if (Time.Hour < StartHour || Time.Hour >= EndHour) return;
            if ((Symbol.Spread / Symbol.PipSize) > MaxSpread) return;
            if ((Time - _lastTime).TotalSeconds < 1) return;
            if (_adx1.ADX.LastValue < MinAdx) return;

            // فتح صفقات الاتجاه السريعة فقط عندما لا تكون سلسلة الانعكاسات نشطة
            if (hedgePos.Length == 0 && trendPos.Length < MaxTrendTrades)
            {
                OpenTrendTrade(trendPos);
            }
        }

        private void ManageAllPositions(Position[] trendPos, Position[] hedgePos, Position[] allPos)
        {
            double totalNet = allPos.Sum(p => p.NetProfit);

            // صمام أمان الطوارئ لحماية الرصيد من الانهيار
            if (totalNet <= -EmergencyMaxLoss)
            {
                CloseAll(allPos);
                return;
            }

            // 1. إدارة سلسلة الانعكاسات المتبادلة (Ping-Pong Hedging)
            if (hedgePos.Length > 0)
            {
                // إغلاق السلة كاملة بضغطة واحدة فور تحقيق ربح التسوية (+1.50$)
                if (totalNet >= BasketRecoveryTP)
                {
                    CloseAll(allPos);
                    return;
                }

                // فحص آخر صفقة معاكسة: إذا انعكس السعر عليها وخسرت 2 دولار، افتح صفقة عكسها فوراً!
                var lastHedge = hedgePos.Last();
                if (lastHedge.NetProfit <= -ReverseTriggerLoss && hedgePos.Length < MaxHedgeSteps && (Time - _lastTime).TotalSeconds >= 2)
                {
                    TradeType nextDir = lastHedge.TradeType == TradeType.Buy ? TradeType.Sell : TradeType.Buy;
                    double buyLots = allPos.Where(p => p.TradeType == TradeType.Buy).Sum(p => Symbol.VolumeInUnitsToQuantity(p.VolumeInUnits));
                    double sellLots = allPos.Where(p => p.TradeType == TradeType.Sell).Sum(p => Symbol.VolumeInUnitsToQuantity(p.VolumeInUnits));

                    double netDiff = nextDir == TradeType.Buy ? Math.Max(0, sellLots - buyLots) : Math.Max(0, buyLots - sellLots);
                    double nextLots = Math.Min(Math.Round(netDiff + BaseLots, 2), 0.40);

                    if (nextLots >= 0.01)
                    {
                        var res = ExecuteMarketOrder(nextDir, SymbolName, Symbol.QuantityToVolumeInUnits(nextLots), HedgeTag);
                        if (res.IsSuccessful) _lastTime = Time;
                    }
                }
                return;
            }

            // 2. إدارة صفقات الاتجاه العادية قبل تفعيل الانعكاس
            foreach (var p in trendPos)
            {
                if (p.NetProfit >= SingleTP)
                {
                    ClosePosition(p);
                    return;
                }
            }

            if (totalNet > _peakBasketProfit)
                _peakBasketProfit = totalNet;

            if (_peakBasketProfit >= BasketTrailStart)
            {
                double minKeep = _peakBasketProfit * (BasketTrailKeepPct / 100.0);
                if (totalNet <= minKeep)
                {
                    CloseAll(allPos);
                    return;
                }
            }

            double pr = Symbol.Bid, e1 = _ema1.Result.LastValue;
            if (trendPos.Length > 0 && totalNet >= 0)
            {
                bool isBuyBasket = trendPos[0].TradeType == TradeType.Buy;
                if ((isBuyBasket && pr < e1) || (!isBuyBasket && pr > e1))
                {
                    CloseAll(allPos);
                    return;
                }
            }

            // تفعيل أول صفقة معاكسة عند خسارة السلة الأساسية -2.00$
            if (trendPos.Length > 0 && totalNet <= -ReverseTriggerLoss)
            {
                bool isBuyBasket = trendPos[0].TradeType == TradeType.Buy;
                TradeType firstHedgeDir = isBuyBasket ? TradeType.Sell : TradeType.Buy;
                double totalTrendLots = trendPos.Sum(p => Symbol.VolumeInUnitsToQuantity(p.VolumeInUnits));
                double hedgeLots = Math.Min(Math.Round(totalTrendLots + BaseLots, 2), 0.30);

                if (hedgeLots >= 0.01)
                {
                    var res = ExecuteMarketOrder(firstHedgeDir, SymbolName, Symbol.QuantityToVolumeInUnits(hedgeLots), HedgeTag);
                    if (res.IsSuccessful) _lastTime = Time;
                }
            }
        }

        private void OpenTrendTrade(Position[] trendPos)
        {
            double pr = Symbol.Bid, e1 = _ema1.Result.LastValue, e5 = _ema5.Result.LastValue, r = _rsi1.Result.LastValue;
            double vol = Symbol.QuantityToVolumeInUnits(BaseLots);

            bool upTrend = (pr > e1) && (pr > e5) && (r > 51 && r < 72);
            bool downTrend = (pr < e1) && (pr < e5) && (r < 49 && r > 28);

            if (trendPos.Length > 0)
            {
                TradeType existingDir = trendPos[0].TradeType;
                if (existingDir == TradeType.Buy && !upTrend) return;
                if (existingDir == TradeType.Sell && !downTrend) return;
            }

            if (upTrend)
            {
                if (ExecuteMarketOrder(TradeType.Buy, SymbolName, vol, TrendTag).IsSuccessful) _lastTime = Time;
            }
            else if (downTrend)
            {
                if (ExecuteMarketOrder(TradeType.Sell, SymbolName, vol, TrendTag).IsSuccessful) _lastTime = Time;
            }
        }

        private void CloseAll(Position[] positions)
        {
            foreach (var p in positions)
                ClosePosition(p);
            _peakBasketProfit = 0;
        }
    }
}
