using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BotGridV1.Models.SQLite;
using Binance.Net.Clients;
using Binance.Net.Enums;
using CryptoExchange.Net.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http.HttpResults;
using System.Threading;
using System.Collections.Generic;

namespace BotGridV1.Services
{
    public class BotWorkerService : BackgroundService
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger<BotWorkerService> _logger;
        private readonly DiscordService? _discordService;
        private BinanceSocketClient? _socketClient;
        private CancellationTokenSource? _cancellationTokenSource;
        private bool _isRunning = false;
        private readonly object _lockObject = new object();
        private List<OrderCache> _orderCache = new List<OrderCache>();
        private DateTime _lastBuyTime = DateTime.MinValue;

        private DateTime _lastSellTime = DateTime.MinValue;
        private readonly SemaphoreSlim _sellSemaphore = new(1, 1); // Prevent overlapping sells


        private readonly TimeSpan _minBuyInterval = TimeSpan.FromSeconds(2); // Prevent duplicate buys
        private readonly TimeSpan _minSellInterval = TimeSpan.FromSeconds(1); // Prevent duplicate sells
        private DateTime? _waitBuyTime = null; // เวลาที่เริ่มรอซื้อ (เมื่อไม่มี openSellOrders)
        private DbSetting? _currentConfig;
        private bool _pauseBuyDueToInsufficientBalance = false; // Skip buy until a sell succeeds
        private bool _pauseBuyDueToBorrowBanned = false; // Skip buy until Binance allows borrow (error -3012)
        private bool _buyPauseLocked = false; // When true, sell must NOT auto-clear buy pause
        private decimal? _stopBuyBelowPrice = null; // If current price < this, do not open Buy
        private bool _hasLoggedStopBuyBelow = false; // Log stop-buy-below only once until price recovers
        private bool _hasLoggedMarginLevelPause = false; // Log "Buy paused: Margin level" only once per pause
        private DateTime _lastBorrowableCheckUtc = DateTime.MinValue;
        private string? _borrowBanStatusMessage = null;
        private decimal? _currentBuyThreshold = null; // Current buy threshold calculated in ProcessPriceUpdateAsync
        private decimal? _isSold_Price = null;
        private bool test = false; // true  false
        private decimal? _MaxMaginLeavel_To_Stop = 1.5m;
        private static readonly TimeSpan BorrowableCheckInterval = TimeSpan.FromMinutes(15);
        private static readonly string[] BorrowWatchAssets = { "USDT", "USDC", "XRP", "BTC", "ETH", "BNB" };

        public bool IsBuyPausedDueToInsufficientBalance
        {
            get
            {
                lock (_lockObject)
                {
                    return _pauseBuyDueToInsufficientBalance;
                }
            }
        }

        /// <summary>Buy paused because Binance returned -3012 Borrow is banned for this asset.</summary>
        public bool IsBuyPausedDueToBorrowBanned
        {
            get
            {
                lock (_lockObject)
                {
                    return _pauseBuyDueToBorrowBanned;
                }
            }
        }

        public string? BorrowBanStatusMessage
        {
            get
            {
                lock (_lockObject)
                {
                    return _borrowBanStatusMessage;
                }
            }
        }

        public bool IsBuyPaused
        {
            get
            {
                lock (_lockObject)
                {
                    return _pauseBuyDueToInsufficientBalance || _pauseBuyDueToBorrowBanned;
                }
            }
        }

        /// <summary>When locked, successful sell will not auto-set buy pause to false.</summary>
        public bool IsBuyPauseLocked
        {
            get
            {
                lock (_lockObject)
                {
                    return _buyPauseLocked;
                }
            }
        }

        /// <summary>Price floor: if market price is below this value, Buy is blocked. null = disabled.</summary>
        public decimal? StopBuyBelowPrice
        {
            get
            {
                lock (_lockObject)
                {
                    return _stopBuyBelowPrice;
                }
            }
        }

        public decimal? CurrentBuyThreshold
        {
            get
            {
                lock (_lockObject)
                {
                    return _currentBuyThreshold;
                }
            }
        }
        public decimal? Pa_isSold_Price
        {
            get
            {
                lock (_lockObject)
                {
                    return _isSold_Price;
                }
            }
        }
        public void ResetBuyPauseDueToInsufficientBalance()
        {
            lock (_lockObject)
            {
                _pauseBuyDueToInsufficientBalance = false;
                _hasLoggedMarginLevelPause = false;
            }
            _logger.LogInformation("Buy pause due to insufficient balance has been manually reset.");
        }

        public void ResetBuyPauseDueToBorrowBanned()
        {
            lock (_lockObject)
            {
                _pauseBuyDueToBorrowBanned = false;
                _borrowBanStatusMessage = null;
                _lastBorrowableCheckUtc = DateTime.MinValue;
            }
            _logger.LogInformation("Buy pause due to Binance borrow ban has been manually reset.");
        }

        private readonly IHttpClientFactory? _httpClientFactory;
        private const string BinanceMarginBaseUrl = "https://api.binance.com";
        private const decimal MarginLevelMinForBuy = 1.4m;
        private const int BinanceBorrowBannedErrorCode = -3012;

        public BotWorkerService(IServiceProvider serviceProvider, ILogger<BotWorkerService> logger, DiscordService? discordService = null, IHttpClientFactory? httpClientFactory = null)
        {
            _serviceProvider = serviceProvider;
            _logger = logger;
            _discordService = discordService;
            _httpClientFactory = httpClientFactory;
        }

        public void SetBuyPauseState(bool pause)
        {
            lock (_lockObject)
            {
                _pauseBuyDueToInsufficientBalance = pause;
                if (!pause)
                {
                    _hasLoggedMarginLevelPause = false;
                    // Manual resume also clears borrow-ban pause
                    _pauseBuyDueToBorrowBanned = false;
                    _borrowBanStatusMessage = null;
                    _lastBorrowableCheckUtc = DateTime.MinValue;
                }
            }

            if (pause)
            {
                _logger.LogWarning("Buy logic manually paused.");
            }
            else
            {
                _logger.LogInformation("Buy logic manually resumed.");
            }
        }

        /// <summary>
        /// Lock/unlock buy-pause auto-resume after sell.
        /// Lock=true: sell จะไม่ปลด pause อัตโนมัติ. Lock=false: กลับไปพฤติกรรมเดิม (ขายแล้วปลด pause ได้).
        /// ไม่เปลี่ยนค่า pause เอง — ใช้คู่กับ SetBuyPauseState.
        /// </summary>
        public void SetBuyPauseLock(bool locked)
        {
            lock (_lockObject)
            {
                _buyPauseLocked = locked;
            }

            if (locked)
                _logger.LogWarning("Buy pause LOCKED: sell will NOT auto-resume buy.");
            else
                _logger.LogInformation("Buy pause UNLOCKED: sell can auto-resume buy again.");
        }

        /// <summary>
        /// Set price zone that blocks Buy when market price is below the value.
        /// Pass null or &lt;= 0 to clear/disable.
        /// </summary>
        public void SetStopBuyBelowPrice(decimal? price)
        {
            lock (_lockObject)
            {
                if (!price.HasValue || price.Value <= 0)
                {
                    _stopBuyBelowPrice = null;
                    _hasLoggedStopBuyBelow = false;
                }
                else
                {
                    _stopBuyBelowPrice = price.Value;
                    _hasLoggedStopBuyBelow = false;
                }
            }

            if (_stopBuyBelowPrice.HasValue)
                _logger.LogWarning("Stop-buy-below set to {Price}. No Buy when price < {Price}.", _stopBuyBelowPrice.Value, _stopBuyBelowPrice.Value);
            else
                _logger.LogInformation("Stop-buy-below cleared. Buy zone restriction disabled.");
        }

        #region Start Stop
        public bool IsRunning => _isRunning;
        public async Task<bool> StartAsync(int? configId = null)
        {
            if (_isRunning)
            {
                _logger.LogWarning("Bot worker is already running");
                return false;
            }

            try
            {
                using var scope = _serviceProvider.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await context.Database.EnsureCreatedAsync();

                var config = configId.HasValue
                    ? await context.DbSettings.FindAsync(configId.Value)
                    : await context.DbSettings.FirstOrDefaultAsync();

                if (config == null || string.IsNullOrEmpty(config.API_KEY) || string.IsNullOrEmpty(config.API_SECRET))
                {
                    // Alert to Discord only (no logging to save RAM/CPU)
                    // แจ้งเตือนไปยัง Discord เท่านั้น (ไม่ log เพื่อประหยัด RAM/CPU)
                    if (_discordService != null && config != null)
                    {
                        await _discordService.LogErrorAsync(config.DisCord_Hook1, config.DisCord_Hook2,
                            "Configuration not found or API credentials missing", "Bot start failed");
                    }
                    return false;
                }

                if (string.IsNullOrEmpty(config.SYMBOL))
                {
                    // Alert to Discord only (no logging to save RAM/CPU)
                    // แจ้งเตือนไปยัง Discord เท่านั้น (ไม่ log เพื่อประหยัด RAM/CPU)
                    if (_discordService != null)
                    {
                        await _discordService.LogErrorAsync(config.DisCord_Hook1, config.DisCord_Hook2,
                            "Symbol not configured", "Bot start failed");
                    }
                    return false;
                }

                // Store config for Discord logging
                _currentConfig = config;

                // Load initial order cache
                await ReloadOrderCacheAsync(context, config.Id);

                // Create socket client
                _socketClient = new BinanceSocketClient();
                _cancellationTokenSource = new CancellationTokenSource();

                // Subscribe to trade updates
                var symbol = config.SYMBOL;
                var subscription = await _socketClient.SpotApi.ExchangeData.SubscribeToTradeUpdatesAsync(
                    symbol,
                    async data =>
                    {
                        await ProcessPriceUpdateAsync(data.Data.Price, config);
                    },
                    _cancellationTokenSource.Token);

                if (!subscription.Success)
                {
                    // Alert to Discord only (no logging to save RAM/CPU)
                    // แจ้งเตือนไปยัง Discord เท่านั้น (ไม่ log เพื่อประหยัด RAM/CPU)
                    if (_discordService != null)
                    {
                        await _discordService.LogErrorAsync(config.DisCord_Hook1, config.DisCord_Hook2,
                            $"Failed to subscribe to {symbol}", subscription.Error?.Message ?? "Unknown error");
                    }
                    return false;
                }

                _isRunning = true;
                _logger.LogInformation($"Bot worker started for symbol: {symbol}");

                // Log to Discord
                if (_discordService != null)
                {
                    await _discordService.LogStartAsync(config.DisCord_Hook1, config.DisCord_Hook2, symbol, config.Id);
                }

                return true;
            }
            catch (Exception ex)
            {
                // Alert to Discord only (no logging to save RAM/CPU)
                // แจ้งเตือนไปยัง Discord เท่านั้น (ไม่ log เพื่อประหยัด RAM/CPU)
                if (_discordService != null && _currentConfig != null)
                {
                    await _discordService.LogErrorAsync(_currentConfig.DisCord_Hook1, _currentConfig.DisCord_Hook2,
                        "Error starting bot worker", ex.Message);
                }
                return false;
            }
        }
        /// <summary>Reload current config from DB (e.g. after SwitchTradingMode). No-op if bot not running.</summary>
        public async Task RefreshConfigFromDbAsync(int configId)
        {
            if (!_isRunning)
                return;
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var fresh = await context.DbSettings.FindAsync(configId);
                if (fresh != null)
                    _currentConfig = fresh;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "RefreshConfigFromDb failed for ConfigId {ConfigId}", configId);
            }
        }

        public async Task StopAsync()
        {
            if (!_isRunning)
            {
                return;
            }

            try
            {
                var symbol = _currentConfig?.SYMBOL;
                _cancellationTokenSource?.Cancel();
                _socketClient?.Dispose();
                _socketClient = null;
                _isRunning = false;
                _orderCache.Clear();
                _waitBuyTime = null; // Reset เวลารอซื้อเมื่อ bot หยุด
                lock (_lockObject)
                {
                    _currentBuyThreshold = null; // Clear buy threshold when bot stops
                    _isSold_Price = null; // Clear sold price when bot stops
                }
                _logger.LogInformation("Bot worker stopped");

                // Log to Discord
                if (_discordService != null && _currentConfig != null)
                {
                    await _discordService.LogStopAsync(_currentConfig.DisCord_Hook1, _currentConfig.DisCord_Hook2, symbol);
                }

                _currentConfig = null;
            }
            catch (Exception ex)
            {
                // Alert to Discord only (no logging to save RAM/CPU)
                // แจ้งเตือนไปยัง Discord เท่านั้น (ไม่ log เพื่อประหยัด RAM/CPU)
                if (_discordService != null && _currentConfig != null)
                {
                    await _discordService.LogErrorAsync(_currentConfig.DisCord_Hook1, _currentConfig.DisCord_Hook2,
                        "Error stopping bot worker", ex.Message);
                }
            }
        }
        #endregion
        private async Task ProcessPriceUpdateAsync(decimal currentPrice, DbSetting config)
        {
            try
            {
                // Quick check to prevent processing if we just bought (outside lock for performance)
                // ตรวจสอบเบื้องต้นเพื่อป้องกันการประมวลผลถ้าเพิ่งซื้อไป (นอก lock เพื่อประสิทธิภาพ)
                // But allow processing if _lastBuyTime is still at initial value (DateTime.MinValue)
                // แต่ให้ประมวลผลได้ถ้า _lastBuyTime ยังเป็นค่าเริ่มต้น (DateTime.MinValue)
                var timeSinceLastBuy = DateTime.UtcNow - _lastBuyTime;
                if (_lastBuyTime != DateTime.MinValue && timeSinceLastBuy < _minBuyInterval)
                {
                    return; // Too soon after last buy, skip processing
                }

                using var scope = _serviceProvider.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

                // Reload cache if needed (when sold orders are removed)
                // โหลดแคชใหม่หากจำเป็น (เมื่อคำสั่งขายถูกลบออก)
                lock (_lockObject)
                {
                    if (_orderCache.Count(o => o.Status == "WAITING_SELL") <= 2)
                    {
                        // Will reload after lock
                    }
                }

                // Reload outside lock to avoid blocking
                if (_orderCache.Count(o => o.Status == "WAITING_SELL") <= 2)
                {
                    await ReloadOrderCacheAsync(context, config.Id);
                }

                // Get orders waiting to sell (top 20, sorted by sell price ascending)
                // รับคำสั่งซื้อรอขาย (20 อันดับแรก เรียงตามราคาขายจากน้อยไปมาก)
                List<OrderCache> waitingSellOrders;
                lock (_lockObject)
                {
                    waitingSellOrders = _orderCache
                        .Where(o => o.Status == "WAITING_SELL" && o.Setting_ID == config.Id)
                        .OrderBy(o => o.PriceWaitSell)
                        .Take(20)
                        .ToList();
                }

                // Get last action order (top 1 order by ID desc)
                // รับ order action ล่าสุด (top 1 order by ID desc)
                //var lastActionOrder_XX = await context.DbOrders
                //    .Where(o => o.Setting_ID == config.Id)
                //    .OrderByDescending(o => o.Id)
                //    .FirstOrDefaultAsync();

                var lastActionOrder = await context.DbOrders
                    .Where(o => o.Setting_ID == config.Id &&
                               (o.DateBuy != null || o.DateSell != null))
                    .OrderByDescending(o => o.DateSell ?? o.DateBuy)
                    .FirstOrDefaultAsync();

                // Get open sell orders (Status WAITING_SELL, top 20, order by PriceWaitSell asc)
                // รับ order ขายที่เปิดอยู่ (Status WAITING_SELL, top 20, order by PriceWaitSell asc)
                // SQLite doesn't support decimal in ORDER BY, so we order in memory after fetching
                // SQLite ไม่รองรับ decimal ใน ORDER BY ดังนั้นเราจะเรียงใน memory หลังจากดึงข้อมูล
                var openSellOrders = await context.DbOrders
                    .Where(o => o.Setting_ID == config.Id && o.Status == "WAITING_SELL" && o.PriceWaitSell.HasValue)
                    .ToListAsync();

                openSellOrders = openSellOrders
                    .OrderBy(o => o.PriceWaitSell)
                    .Take(20)
                    .ToList();

                bool shouldCheckBuy = false;
                decimal? buyThreshold = null;

                // Check if last action is a completed order (Buy or Sold, not WAITING_SELL)
                // ตรวจสอบว่า action ล่าสุดเป็น order ที่ถูก Action แล้ว (Buy หรือขายแล้ว ไม่ใช่รอขาย)
                if (lastActionOrder == null)
                {
                    // No orders at all - should buy immediately
                    // ไม่มี order เลย - ควรซื้อทันที
                    shouldCheckBuy = true;
                    _logger.LogInformation($"No orders found in database for Config ID {config.Id}. Will attempt to buy at current price: {currentPrice}");
                    // Store null threshold (no threshold - buy immediately)
                    lock (_lockObject)
                    {
                        //1
                        _currentBuyThreshold = null;
                    }
                }
                // Last action is completed (SOLD or other completed status)
                // Action ล่าสุดเสร็จสมบูรณ์แล้ว (SOLD หรือ status อื่นที่เสร็จแล้ว)
                else if (lastActionOrder.Status == "SOLD" && lastActionOrder.PriceSellActual.HasValue)
                {
                    // Last action is Sold - use PriceSellActual for threshold calculation
                    // Action ล่าสุดเป็นขายแล้ว - ใช้ PriceSellActual ในการคำนวณ threshold
                    // A - (A * 2 / 100)
                    // *****************************************
                    // **  ต้องหาจุดซื้่อขาย
                    // *****************************************
                    //1

                    buyThreshold = await CheckBuy_SOLD(context, config, lastActionOrder.PriceSellActual.Value);
                    // buyThreshold = lastActionOrder.PriceSellActual.Value - (lastActionOrder.PriceSellActual.Value * config.PERCEN_BUY / 100);
                    decimal buyThresholdRunUp_Buy = lastActionOrder.PriceSellActual.Value + (lastActionOrder.PriceSellActual.Value * config.PERCEN_BUY / 100);

                    // Store buyThreshold for API access (keep previous value if CheckBuy_SOLD returns null)
                    // เก็บ buyThreshold สำหรับ API (เก็บค่าเดิมไว้ถ้า CheckBuy_SOLD return null)
                    lock (_lockObject)
                    {
                        // Only update if we got a valid threshold, otherwise keep the previous value
                        // อัปเดตเฉพาะเมื่อได้ threshold ที่ถูกต้อง มิฉะนั้นเก็บค่าเดิมไว้
                        if (buyThreshold.HasValue)
                        {
                            //2
                            _currentBuyThreshold = buyThreshold;
                        }
                        // If CheckBuy_SOLD returns null, keep the previous threshold value
                        // ถ้า CheckBuy_SOLD return null ให้เก็บค่า threshold เดิมไว้
                    }

                    // ตั้งเวลาเริ่มต้นรอซื้อเมื่อไม่มี openSellOrders
                    // Set initial wait time when there are no openSellOrders
                    if (currentPrice < buyThresholdRunUp_Buy && openSellOrders.Count == 0 && !_waitBuyTime.HasValue)
                    {
                        _waitBuyTime = DateTime.UtcNow;
                    }
                    // Reset เวลารอซื้อเมื่อมี openSellOrders ใหม่
                    // Reset wait time when new openSellOrders appear
                    else if (openSellOrders.Count > 0 && _waitBuyTime.HasValue)
                    {
                        _waitBuyTime = null;
                    }

                    // ตรวจสอบว่าผ่านไป 5 นาทีแล้วหรือยัง (เมื่อไม่มี openSellOrders)
                    // Check if 5 minutes have passed (when there are no openSellOrders)
                    bool wait5MinutesPassed = _waitBuyTime.HasValue &&
                        (DateTime.UtcNow - _waitBuyTime.Value) >= TimeSpan.FromMinutes(5) &&
                        openSellOrders.Count == 0 && currentPrice < buyThresholdRunUp_Buy;

                    // Use stored threshold if buyThreshold is null (from CheckBuy_SOLD)
                    // ใช้ threshold ที่เก็บไว้ถ้า buyThreshold เป็น null (จาก CheckBuy_SOLD)
                    decimal? thresholdToCheck = buyThreshold ?? _currentBuyThreshold;
                    if (thresholdToCheck.HasValue && (currentPrice <= thresholdToCheck.Value || (currentPrice >= buyThresholdRunUp_Buy && openSellOrders.Count == 0) || wait5MinutesPassed))
                    {
                        shouldCheckBuy = true;
                        _waitBuyTime = null;
                    }
                }
                else if (!string.IsNullOrEmpty(lastActionOrder.OrderBuyID) && lastActionOrder.PriceBuy.HasValue)
                {

                    // Last action is Buy (but not SOLD yet) - use PriceBuy for threshold calculation
                    // Action ล่าสุดเป็น Buy (แต่ยังไม่ขาย) - ใช้ PriceBuy ในการคำนวณ threshold
                    //   buyThreshold = lastActionOrder.PriceBuy.Value * (1 - config.PERCEN_BUY / 100);
                    // A - (A * 2 / 100)
                    // Update Function 31/12/2025
                    buyThreshold = await CheckBuy_waillsell(context, config, lastActionOrder.PriceBuy.Value);

                    // Store buyThreshold for API access
                    lock (_lockObject)
                    {
                        _currentBuyThreshold = buyThreshold;
                    }

                    //buyThreshold = lastActionOrder.PriceBuy.Value - (lastActionOrder.PriceBuy.Value * config.PERCEN_BUY / 100);
                    if (currentPrice <= buyThreshold)
                    {
                        shouldCheckBuy = true;
                    }
                }
                else if (lastActionOrder.Status == "WAITING_SELL")
                {
                    // Last action is WAITING_SELL - find the most recent SOLD order to calculate threshold
                    // Action ล่าสุดเป็น WAITING_SELL - หา order ที่ SOLD ล่าสุดเพื่อคำนวณ threshold
                    var lastSoldOrder = await context.DbOrders
                        .Where(o => o.Setting_ID == config.Id &&
                                   o.Status == "SOLD" &&
                                   o.PriceSellActual.HasValue)
                        .OrderByDescending(o => o.DateSell ?? o.DateBuy)
                        .FirstOrDefaultAsync();

                    if (lastSoldOrder != null)
                    {
                        // Use the most recent SOLD order to calculate threshold
                        // ใช้ order ที่ SOLD ล่าสุดเพื่อคำนวณ threshold
                        //2
                        buyThreshold = await CheckBuy_SOLD(context, config, lastSoldOrder.PriceSellActual.Value);
                        decimal buyThresholdRunUp_Buy = lastSoldOrder.PriceSellActual.Value + (lastSoldOrder.PriceSellActual.Value * config.PERCEN_BUY / 100);

                        // Store buyThreshold for API access (keep previous value if CheckBuy_SOLD returns null)
                        // เก็บ buyThreshold สำหรับ API (เก็บค่าเดิมไว้ถ้า CheckBuy_SOLD return null)
                        lock (_lockObject)
                        {
                            // Only update if we got a valid threshold, otherwise keep the previous value
                            // อัปเดตเฉพาะเมื่อได้ threshold ที่ถูกต้อง มิฉะนั้นเก็บค่าเดิมไว้
                            if (buyThreshold.HasValue)
                            {
                                _currentBuyThreshold = buyThreshold;
                            }
                            // If CheckBuy_SOLD returns null, keep the previous threshold value
                            // ถ้า CheckBuy_SOLD return null ให้เก็บค่า threshold เดิมไว้
                        }

                        // Use stored threshold if buyThreshold is null (from CheckBuy_SOLD)
                        // ใช้ threshold ที่เก็บไว้ถ้า buyThreshold เป็น null (จาก CheckBuy_SOLD)
                        decimal? thresholdToCheck = buyThreshold ?? _currentBuyThreshold;
                        if (thresholdToCheck.HasValue && (currentPrice <= thresholdToCheck.Value || (currentPrice >= buyThresholdRunUp_Buy && openSellOrders.Count == 0)))
                        {
                            shouldCheckBuy = true;
                        }
                    }
                    else
                    {
                        // No SOLD orders found - keep previous threshold or set to null if none exists
                        // ไม่พบ order ที่ SOLD - เก็บ threshold เดิมไว้หรือ set เป็น null ถ้าไม่มี
                        lock (_lockObject)
                        {
                            // Only clear if we don't have a previous threshold
                            // ล้างเฉพาะเมื่อไม่มี threshold เดิม
                            if (!_currentBuyThreshold.HasValue)
                            {
                                _currentBuyThreshold = null;
                            }
                        }
                    }
                }
                else
                {
                    // No valid threshold - clear stored value only if no previous threshold exists
                    // ไม่มี threshold ที่ถูกต้อง - ล้างค่าเฉพาะเมื่อไม่มี threshold เดิม
                    lock (_lockObject)
                    {
                        // Only clear if we don't have a previous threshold
                        // ล้างเฉพาะเมื่อไม่มี threshold เดิม
                        if (!_currentBuyThreshold.HasValue)
                        {
                            _currentBuyThreshold = null;
                        }
                    }
                }

                // If lastActionOrder.Status == "WAITING_SELL", we don't check buy (waiting to sell)
                // ถ้า lastActionOrder.Status == "WAITING_SELL" เราไม่ตรวจสอบการซื้อ (รอขายอยู่)

                // Skip buy logic until a sell occurs if we previously paused due to low balance
                if (_pauseBuyDueToInsufficientBalance)
                {
                    _logger.LogDebug("Buy logic skipped because bot is paused due to insufficient balance. Waiting for sell before resuming.");
                    shouldCheckBuy = false;
                }

                // Separate pause: Binance borrow banned (-3012). Poll allAssets every 2 minutes; resume when USDT isBorrowable.
                if (_pauseBuyDueToBorrowBanned)
                {
                    await PollBorrowableAndMaybeResumeAsync(config);
                    shouldCheckBuy = false;
                }

                // Price zone: if market price < StopBuyBelowPrice → do not open Buy
                if (shouldCheckBuy && _stopBuyBelowPrice.HasValue && _stopBuyBelowPrice.Value > 0)
                {
                    if (currentPrice < _stopBuyBelowPrice.Value)
                    {
                        if (!_hasLoggedStopBuyBelow)
                        {
                            _hasLoggedStopBuyBelow = true;
                            _logger.LogWarning(
                                "Buy blocked by stop-buy-below zone: price {Price} < {Floor}. No buy until price >= {Floor}.",
                                currentPrice,
                                _stopBuyBelowPrice.Value,
                                _stopBuyBelowPrice.Value);
                        }
                        shouldCheckBuy = false;
                    }
                    else if (_hasLoggedStopBuyBelow)
                    {
                        _hasLoggedStopBuyBelow = false;
                        _logger.LogInformation(
                            "Buy zone cleared: price {Price} >= stop-buy-below {Floor}. Buy allowed again.",
                            currentPrice,
                            _stopBuyBelowPrice.Value);
                    }
                }

                // Before buy: require Margin Level >= _MaxMaginLeavel_To_Stop (e.g. 2.5); else pause buy
                if (shouldCheckBuy && config.UseMarginCross)
                {
                    try
                    {
                        var restClient = CreateBinanceClient(config);
                        var marginAccountResult = await restClient.SpotApi.Account.GetMarginAccountInfoAsync();
                        decimal? ml = marginAccountResult.Success ? marginAccountResult.Data.MarginLevel : null;
                        decimal threshold = _MaxMaginLeavel_To_Stop ?? 2.5m;
                        if (!ml.HasValue || ml.Value < threshold)
                        {
                            lock (_lockObject)
                            {
                                var shouldLog = !_hasLoggedMarginLevelPause;
                                _pauseBuyDueToInsufficientBalance = true;
                                _hasLoggedMarginLevelPause = true;
                                if (shouldLog)
                                {
                                    _logger.LogWarning(
                                        "Buy paused: Margin level {ML} < {Threshold}. No buy until ML >= {Threshold} or manual resume.",
                                        ml.HasValue ? ml.Value.ToString("F2") : "N/A",
                                        threshold,
                                        threshold);
                                }
                            }
                            shouldCheckBuy = false;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to get margin level; skipping buy this cycle.");
                        shouldCheckBuy = false;
                    }
                }

                if (shouldCheckBuy)
                {
                    await CheckAndBuyAsync(context, config, currentPrice, lastActionOrder, openSellOrders);
                }

                // Check if any waiting sell orders should be executed (one at a time)
                // ตรวจสอบว่าควรดำเนินการคำสั่งขายที่รออยู่หรือไม่ (ครั้งละ 1 order)
                await CheckAndSellAsync(context, config, currentPrice);
            }
            catch (Exception ex)
            {
                // Alert to Discord only (no logging to save RAM/CPU)
                // แจ้งเตือนไปยัง Discord เท่านั้น (ไม่ log เพื่อประหยัด RAM/CPU)
                if (_discordService != null && config != null)
                {
                    await _discordService.LogErrorAsync(
                        config.DisCord_Hook1,
                        config.DisCord_Hook2,
                        $"Error processing price update for {config.SYMBOL}",
                        ex.Message
                    );
                }
            }
        }

        #region no
        private async Task CheckAndBuyAsync(ApplicationDbContext context, DbSetting config, decimal currentPrice, DbOrder? lastActionOrder = null, List<DbOrder>? openSellOrders = null)
        {
            // Use a flag to track if we successfully acquired the buy lock
            // ใช้ flag เพื่อติดตามว่าเราได้ lock สำหรับการซื้อสำเร็จหรือไม่
            bool buyLockAcquired = false;

            try
            {
                // Critical section: Check and update _lastBuyTime atomically
                // ส่วนสำคัญ: ตรวจสอบและอัปเดต _lastBuyTime แบบ atomic
                lock (_lockObject)
                {
                    // Double check to prevent duplicate buys
                    // ตรวจสอบซ้ำเพื่อป้องกันการซื้อซ้ำ
                    // But allow if _lastBuyTime is still at initial value (first buy ever)
                    // แต่ให้ผ่านได้ถ้า _lastBuyTime ยังเป็นค่าเริ่มต้น (การซื้อครั้งแรก)
                    if (_lastBuyTime != DateTime.MinValue && DateTime.UtcNow - _lastBuyTime < _minBuyInterval)
                    {
                        _logger.LogDebug($"Buy skipped: Too soon after last buy. Time since last buy: {DateTime.UtcNow - _lastBuyTime}");
                        return;
                    }

                    // Update _lastBuyTime BEFORE placing order to prevent race condition
                    // อัปเดต _lastBuyTime ก่อนวางคำสั่งซื้อเพื่อป้องกัน race condition
                    _lastBuyTime = DateTime.UtcNow;
                    buyLockAcquired = true;
                    _logger.LogInformation($"Buy lock acquired at {_lastBuyTime:yyyy-MM-dd HH:mm:ss.fff}. Proceeding with buy order.");
                }

                // If we didn't acquire the lock, return immediately
                // ถ้าเราไม่ได้ lock ให้ return ทันที
                if (!buyLockAcquired)
                {
                    return;
                }

                // Safety: block buy when price is below stop-buy-below zone
                if (_stopBuyBelowPrice.HasValue && _stopBuyBelowPrice.Value > 0 && currentPrice < _stopBuyBelowPrice.Value)
                {
                    _logger.LogDebug(
                        "CheckAndBuyAsync blocked: price {Price} < stop-buy-below {Floor}",
                        currentPrice,
                        _stopBuyBelowPrice.Value);
                    return;
                }

                // Re-validate buy condition using fresh data from database
                // ตรวจสอบเงื่อนไขการซื้ออีกครั้งโดยใช้ข้อมูลใหม่จากฐานข้อมูล
                // This prevents race condition where multiple threads pass initial check
                // นี่ป้องกัน race condition ที่หลาย thread ผ่านการตรวจสอบเบื้องต้น
                //var freshLastActionOrder = await context.DbOrders
                //    .Where(o => o.Setting_ID == config.Id)
                //    .OrderByDescending(o => o.Id)
                //    .FirstOrDefaultAsync();
                var freshLastActionOrder = await context.DbOrders
                    .Where(o => o.Setting_ID == config.Id &&
                               (o.DateBuy != null || o.DateSell != null))
                    .OrderByDescending(o => o.DateSell ?? o.DateBuy)
                    .FirstOrDefaultAsync();
                // Check if there's a very recent order (within last 5 seconds) that might not be in cache yet
                // ตรวจสอบว่ามี order ที่เพิ่งสร้าง (ภายใน 5 วินาทีล่าสุด) ที่อาจยังไม่อยู่ใน cache
                var recentOrder = freshLastActionOrder != null &&
                    freshLastActionOrder.DateBuy.HasValue &&
                    (DateTime.UtcNow - freshLastActionOrder.DateBuy.Value).TotalSeconds < 5
                    ? freshLastActionOrder
                    : null;

                if (recentOrder != null && recentOrder.Status == "WAITING_SELL")
                {
                    _logger.LogWarning($"Buy cancelled: Recent order found (ID: {recentOrder.Id}, Status: {recentOrder.Status}) within 5 seconds. Possible duplicate buy prevented.");
                    return; // Recent order exists, don't buy
                }

                decimal? threshold = null;

                // Check if there are no orders at all - should buy immediately
                // ตรวจสอบว่าไม่มี order เลย - ควรซื้อทันที
                if (freshLastActionOrder == null)
                {
                    // No orders at all - proceed to buy immediately (no threshold check)
                    // ไม่มี order เลย - ดำเนินการซื้อทันที (ไม่ต้องตรวจสอบ threshold)
                    _logger.LogInformation($"No orders found in database. Proceeding to buy immediately at price: {currentPrice}");
                    // threshold remains null, so we skip the threshold check below and proceed to buy
                }
                // Last action is completed (not WAITING_SELL)
                // Action ล่าสุดเสร็จสมบูรณ์แล้ว (ไม่ใช่รอขาย)
                else if (freshLastActionOrder.Status == "SOLD" && freshLastActionOrder.PriceSellActual.HasValue)
                {
                    // Last action is Sold - use PriceSellActual
                    // Action ล่าสุดเป็นขายแล้ว - ใช้ PriceSellActual
                    // *****************************************
                    // **  ต้องหาจุดซื้่อขาย
                    // *****************************************
                    // 3 
                    threshold = await CheckBuy_SOLD(context, config, freshLastActionOrder.PriceSellActual.Value);
                    //threshold = freshLastActionOrder.PriceSellActual.Value - (freshLastActionOrder.PriceSellActual.Value * config.PERCEN_BUY / 100);
                }
                else if (!string.IsNullOrEmpty(freshLastActionOrder.OrderBuyID) && freshLastActionOrder.PriceBuy.HasValue)
                {
                    // Last action is Buy - use PriceBuy
                    // Action ล่าสุดเป็น Buy - ใช้ PriceBuy
                    threshold = freshLastActionOrder.PriceBuy.Value - (freshLastActionOrder.PriceBuy.Value * config.PERCEN_BUY / 100);
                }
                else
                {
                    // Last action is WAITING_SELL - don't buy
                    // Action ล่าสุดเป็น WAITING_SELL - ไม่ซื้อ
                    _logger.LogDebug($"Buy cancelled: Last action order is WAITING_SELL (ID: {freshLastActionOrder.Id})");
                    return;
                }
                decimal buyThresholdRunUp_Buy = 0;
                // 1) คำนวณ RunUp เฉพาะเมื่อ lastActionOrder ไม่ใช่ null และ PriceSellActual != null
                if (lastActionOrder != null && lastActionOrder.PriceSellActual != null && openSellOrders.Count() == 0)
                {
                    decimal lastPrice = lastActionOrder.PriceSellActual.Value;
                    buyThresholdRunUp_Buy = lastPrice + (lastPrice * config.PERCEN_BUY / 100);
                }

                // Only check threshold if it was set (not null)
                // ถ้า threshold = null (ไม่มี order) ให้ซื้อทันที
                // ตรวจสอบ threshold เฉพาะเมื่อมีการตั้งค่า (ไม่ใช่ null)
                if (threshold.HasValue && currentPrice > threshold.Value && !(buyThresholdRunUp_Buy > 0 && currentPrice >= buyThresholdRunUp_Buy && openSellOrders.Count() == 0))
                {
                    _logger.LogDebug($"Buy cancelled: Price {currentPrice} is above threshold {threshold.Value}");
                    return; // Price hasn't dropped enough ราคายังไม่ลดลงเพียงพอ
                }

                // If we reach here and threshold is null, it means no orders exist - proceed to buy
                // ถ้าเรามาถึงจุดนี้และ threshold เป็น null หมายความว่าไม่มี order - ดำเนินการซื้อ
                if (threshold == null)
                {
                    _logger.LogInformation($"No threshold check needed (no orders in database). Proceeding to buy at price: {currentPrice}");
                }

                // Create Binance client 
                // สร้างไคลเอนต์ Binance
                var restClient = CreateBinanceClient(config);
                var symbol = config.SYMBOL!;

                // Get buy amount from database configuration
                // รับจำนวนเงินซื้อจากฐานข้อมูลการตั้งค่า
                if (!config.BuyAmountUSD.HasValue || config.BuyAmountUSD.Value <= 0)
                {
                    _logger.LogWarning("BuyAmountUSD is not configured or invalid");
                    return;
                }

                var buyAmountUSD = config.BuyAmountUSD.Value;

                // Margin Cross: before buy, require margin level > 1.4; else stop and alert
                // 1.2 Condition Buy ก่อนเปิดให้เช็ก Swich on Magincross และ คำนวน Margin level > 1.4 ถึงจะ Open Buy
                if (config.UseMarginCross)
                {
                    var marginAccount = await restClient.SpotApi.Account.GetMarginAccountInfoAsync();
                    decimal? marginLevel = marginAccount.Success ? marginAccount.Data.MarginLevel : null;
                    if (!marginLevel.HasValue || marginLevel.Value <= MarginLevelMinForBuy)
                    {
                        if (_discordService != null)
                        {
                            await _discordService.LogMarginLevelAlertAsync(
                                config.DisCord_Hook1,
                                config.DisCord_Hook2,
                                marginLevel,
                                $"Margin level {(marginLevel.HasValue ? marginLevel.Value.ToString("F4") : "N/A")} <= {MarginLevelMinForBuy}. Bot stopped. No buy until level > {MarginLevelMinForBuy}.",
                                symbol,
                                config.Id.ToString()
                            );
                        }
                        await StopAsync();
                        return;
                    }
                }

                // Check account balance (Spot only; Margin Cross does not stop when balance insufficient - 1.4)
                // ตรวจสอบยอดคงเหลือในบัญชี
                if (!config.UseMarginCross)
                {
                    var accountInfo = await restClient.SpotApi.Account.GetAccountInfoAsync();
                    if (!accountInfo.Success)
                    {
                        if (_discordService != null)
                        {
                            await _discordService.LogErrorAsync(
                                config.DisCord_Hook1,
                                config.DisCord_Hook2,
                                $"Failed to get account info for {symbol}",
                                accountInfo.Error?.Message ?? "Unknown error"
                            );
                        }
                        return;
                    }

                    var usdtBalance = accountInfo.Data.Balances.FirstOrDefault(b => b.Asset == "USDT");
                    if (usdtBalance == null || usdtBalance.Available < buyAmountUSD)
                    {
                        _logger.LogWarning($"Insufficient USDT balance. Required: {buyAmountUSD}, Available: {usdtBalance?.Available ?? 0}");

                        _pauseBuyDueToInsufficientBalance = true;

                        if (_discordService != null)
                        {
                            await _discordService.LogErrorAsync(
                                config.DisCord_Hook1,
                                config.DisCord_Hook2,
                                $"Insufficient USDT balance - Stopping bot for {symbol}",
                                $"Required: {buyAmountUSD}, Available: {usdtBalance?.Available ?? 0}"
                            );
                        }
                        return;
                    }
                }

                // Calculate coin quantity from USD amount
                // คำนวณจำนวน Coin จากจำนวนเงิน USD
                // var quantity = CalculateCoinQuantity(buyAmountUSD, currentPrice, symbol);
                if (!test)
                {
                    long buyOrderId;
                    decimal actualCoinQuantity;

                    if (config.UseMarginCross && _httpClientFactory != null)
                    {
                        // Margin Cross buy (MARGIN_BUY)
                        var marginBuy = await PlaceMarginOrderAsync(config, symbol, isBuy: true, buyAmountUSD);
                        if (!marginBuy.success)
                        {
                            if (IsBorrowBannedError(marginBuy.error))
                            {
                                await HandleBorrowBannedOnBuyAsync(config, symbol, marginBuy.error);
                                return; // Do not retry — Binance borrow is banned
                            }

                            if (_discordService != null)
                            {
                                await _discordService.LogBuyNotSuccessAsync(
                                    config.DisCord_Hook1,
                                    config.DisCord_Hook2,
                                    symbol,
                                    marginBuy.error ?? "Unknown error",
                                    0
                                );
                            }
                            await Task.Delay(1000);
                            var retry = await PlaceMarginOrderAsync(config, symbol, isBuy: true, buyAmountUSD);
                            if (!retry.success)
                            {
                                if (IsBorrowBannedError(retry.error))
                                {
                                    await HandleBorrowBannedOnBuyAsync(config, symbol, retry.error);
                                    return;
                                }

                                if (_discordService != null)
                                    await _discordService.LogBuyNotSuccessAsync(config.DisCord_Hook1, config.DisCord_Hook2, symbol, retry.error ?? "Retry failed", 1);
                                return;
                            }
                            buyOrderId = retry.orderId;
                            actualCoinQuantity = retry.executedQty > 0 ? retry.executedQty : retry.origQty;
                        }
                        else
                        {
                            buyOrderId = marginBuy.orderId;
                            actualCoinQuantity = marginBuy.executedQty > 0 ? marginBuy.executedQty : marginBuy.origQty;
                        }
                    }
                    else
                    {
                        // Spot buy
                        var buyOrder = await restClient.SpotApi.Trading.PlaceOrderAsync(
                            symbol: symbol,
                            side: OrderSide.Buy,
                            type: SpotOrderType.Market,
                            quoteQuantity: buyAmountUSD);

                        if (!buyOrder.Success)
                        {
                            if (_discordService != null)
                            {
                                await _discordService.LogBuyNotSuccessAsync(
                                    config.DisCord_Hook1,
                                    config.DisCord_Hook2,
                                    symbol,
                                    buyOrder.Error?.Message ?? "Unknown error",
                                    0
                                );
                            }
                            await Task.Delay(1000);
                            if (_discordService != null)
                            {
                                await _discordService.LogBuyRetryAsync(
                                    config.DisCord_Hook1,
                                    config.DisCord_Hook2,
                                    symbol,
                                    currentPrice,
                                    1,
                                    buyOrder.Error?.Message ?? "Retrying after failure"
                                );
                            }
                            var retryBuyOrder = await restClient.SpotApi.Trading.PlaceOrderAsync(
                                symbol: symbol,
                                side: OrderSide.Buy,
                                type: SpotOrderType.Market,
                                quoteQuantity: buyAmountUSD);
                            if (!retryBuyOrder.Success)
                            {
                                if (_discordService != null)
                                    await _discordService.LogBuyNotSuccessAsync(config.DisCord_Hook1, config.DisCord_Hook2, symbol, retryBuyOrder.Error?.Message ?? "Retry failed", 1);
                                return;
                            }
                            buyOrder = retryBuyOrder;
                        }
                        buyOrderId = buyOrder.Data.Id;
                        actualCoinQuantity = buyOrder.Data.QuantityFilled > 0 ? buyOrder.Data.QuantityFilled : buyOrder.Data.Quantity;
                    }

                    // Calculate sell price with PERCEN_SELL
                    // คำนวณราคาขายด้วย PERCEN_SELL
                    var sellPrice = currentPrice + (currentPrice * config.PERCEN_SELL / 100);

                    // Create order record
                    // สร้างบันทึกการสั่งซื้อ
                    var dbOrder = new DbOrder
                    {
                        Timestamp = DateTime.UtcNow,
                        OrderBuyID = buyOrderId.ToString(),
                        PriceBuy = currentPrice,
                        PriceWaitSell = sellPrice,
                        DateBuy = DateTime.UtcNow,
                        Setting_ID = config.Id,
                        Status = "WAITING_SELL",
                        Symbol = symbol,
                        Quantity = actualCoinQuantity, // Actual quantity from order response
                        BuyAmountUSD = buyAmountUSD, // จำนวนเงินซื้อขาย (USD)
                        CoinQuantity = actualCoinQuantity // จำนวนCoinSell - จำนวน Coin ที่ซื้อมาจริง
                    };

                    context.DbOrders.Add(dbOrder);
                    await context.SaveChangesAsync();

                    // Reset เวลารอซื้อเมื่อซื้อสำเร็จ
                    // Reset wait buy time when buy is successful
                    _waitBuyTime = null;

                    // Update cache (note: _lastBuyTime was already updated before placing order)
                    // อัปเดตแคช (หมายเหตุ: _lastBuyTime ถูกอัปเดตแล้วก่อนวางคำสั่งซื้อ)
                    lock (_lockObject)
                    {
                        _orderCache.Add(new OrderCache
                        {
                            Id = dbOrder.Id,
                            OrderBuyID = dbOrder.OrderBuyID,
                            PriceBuy = dbOrder.PriceBuy,
                            PriceWaitSell = dbOrder.PriceWaitSell ?? 0,
                            Setting_ID = dbOrder.Setting_ID,
                            Status = dbOrder.Status,
                            Symbol = dbOrder.Symbol
                        });
                    }

                    _logger.LogInformation($"Buy order placed: {buyOrderId} at {currentPrice}, Sell target: {sellPrice}");

                    // Log Buy Success to Discord
                    if (_discordService != null)
                    {
                        await _discordService.LogBuyAsync(
                            config.DisCord_Hook1,
                            config.DisCord_Hook2,
                            symbol,
                            currentPrice,
                            actualCoinQuantity,
                            buyAmountUSD,
                            buyOrderId.ToString()
                        );
                    }
                }
            }
            catch (Exception ex)
            {
                // Alert to Discord only (no logging to save RAM/CPU)
                // แจ้งเตือนไปยัง Discord เท่านั้น (ไม่ log เพื่อประหยัด RAM/CPU)
                if (_discordService != null && config != null)
                {
                    await _discordService.LogErrorAsync(
                        config.DisCord_Hook1,
                        config.DisCord_Hook2,
                        $"Error in CheckAndBuyAsync for {config.SYMBOL}",
                        ex.Message
                    );
                }
            }
        }

        private async Task CheckAndSellAsync(ApplicationDbContext context, DbSetting config, decimal currentPrice)
        {
            bool semaphoreAcquired = false;
            try
            {
                semaphoreAcquired = await _sellSemaphore.WaitAsync(0);
                if (!semaphoreAcquired)
                {
                    return; // Another sell is in progress, skip to avoid duplicate processing
                }

                // 1.3 Margin Cross: if system is stopped, start it so sell can run
                if (config.UseMarginCross && !_isRunning)
                {
                    await StartAsync(config.Id);
                    return;
                }

                if (_lastSellTime != DateTime.MinValue && DateTime.UtcNow - _lastSellTime < _minSellInterval)
                {
                    return; // Prevent rapid consecutive sells
                }

                OrderCache? orderToSell = null;

                // พยายามหยิบ order ที่ถึงเป้าจาก cache ก่อน
                // Try to grab target order from cache first
                lock (_lockObject)
                {
                    orderToSell = _orderCache
                        .Where(o => o.Status == "WAITING_SELL" &&
                                    o.Setting_ID == config.Id &&
                                    currentPrice >= o.PriceWaitSell)
                        .OrderBy(o => o.PriceWaitSell)
                        .FirstOrDefault();
                }

                if (orderToSell == null)
                {
                    // ถ้าไม่เจอใน cache ให้โหลดจากฐานข้อมูล (ครั้งละ 1 order ราคาเป้าต่ำสุด)
                    // If not found in cache, load from database (single order with lowest target)
                    var fallbackCandidates = await context.DbOrders
                        .Where(o => o.Setting_ID == config.Id &&
                                    o.Status == "WAITING_SELL" &&
                                    o.PriceWaitSell.HasValue &&
                                    currentPrice >= o.PriceWaitSell.Value)
                        .ToListAsync();

                    var fallbackOrder = fallbackCandidates
                        .OrderBy(o => o.PriceWaitSell)
                        .FirstOrDefault();

                    if (fallbackOrder == null)
                    {
                        return; // No orders reached target
                    }

                    orderToSell = new OrderCache
                    {
                        Id = fallbackOrder.Id,
                        OrderBuyID = fallbackOrder.OrderBuyID,
                        PriceBuy = fallbackOrder.PriceBuy,
                        PriceWaitSell = fallbackOrder.PriceWaitSell ?? 0,
                        Setting_ID = fallbackOrder.Setting_ID,
                        Status = fallbackOrder.Status,
                        Symbol = fallbackOrder.Symbol
                    };
                }

                var dbOrder = await context.DbOrders.FindAsync(orderToSell.Id);
                if (dbOrder == null)
                {
                    lock (_lockObject)
                    {
                        _orderCache.RemoveAll(o => o.Id == orderToSell.Id);
                    }
                    return;
                }

                if (dbOrder.Status != "WAITING_SELL")
                {
                    lock (_lockObject)
                    {
                        _orderCache.RemoveAll(o => o.Id == orderToSell.Id);
                    }
                    return;
                }

                var restClient = CreateBinanceClient(config);
                var symbol = dbOrder.Symbol ?? config.SYMBOL!;
                var waitingSellCount = await context.DbOrders
                    .CountAsync(o => o.Setting_ID == config.Id && o.Status == "WAITING_SELL");
                var isLastWaitingOrder = waitingSellCount <= 1;

                // Place market sell order using coin quantity from database
                // วางคำสั่งขายในตลาดโดยใช้จำนวน Coin จากฐานข้อมูล
                var coinQuantityToSell = dbOrder.CoinQuantity ?? dbOrder.Quantity ?? 0;
                if (coinQuantityToSell <= 0)
                {
                    if (isLastWaitingOrder)
                    {
                        await ForceMarkOrderAsSoldAsync(
                            context,
                            dbOrder,
                            config,
                            currentPrice,
                            0,
                            $"Forced close: coin quantity is zero for final order {dbOrder.Id}."
                        );
                    }
                    else if (_discordService != null)
                    {
                        await _discordService.LogErrorAsync(
                            config.DisCord_Hook1,
                            config.DisCord_Hook2,
                            $"Invalid coin quantity for order {dbOrder.Id}",
                            $"CoinQuantity: {dbOrder.CoinQuantity}, Quantity: {dbOrder.Quantity}"
                        );
                    }
                    return;
                }

                // If this is the last waiting sell order, adjust quantity to available balance
                if (isLastWaitingOrder)
                {
                    var baseAsset = GetBaseAssetFromSymbol(symbol);
                    var accountInfo = await restClient.SpotApi.Account.GetAccountInfoAsync();
                    if (accountInfo.Success)
                    {
                        var baseBalance = accountInfo.Data.Balances
                            .FirstOrDefault(b => string.Equals(b.Asset, baseAsset, StringComparison.OrdinalIgnoreCase));

                        var availableBalance = baseBalance?.Available ?? 0m;
                        if (availableBalance <= 0)
                        {
                            await ForceMarkOrderAsSoldAsync(
                                context,
                                dbOrder,
                                config,
                                currentPrice,
                                0,
                                $"Forced close: No {baseAsset} balance available for final order {dbOrder.Id}."
                            );
                            return;
                        }

                        if (availableBalance < coinQuantityToSell)
                        {
                            coinQuantityToSell = availableBalance;
                        }
                    }
                    else if (_discordService != null)
                    {
                        await _discordService.LogErrorAsync(
                            config.DisCord_Hook1,
                            config.DisCord_Hook2,
                            $"Failed to get account info for {symbol}",
                            accountInfo.Error?.Message ?? "Unknown error"
                        );
                    }
                }

                if (coinQuantityToSell <= 0)
                {
                    await ForceMarkOrderAsSoldAsync(
                        context,
                        dbOrder,
                        config,
                        currentPrice,
                        0,
                        $"Forced close: Adjusted coin quantity is zero for order {dbOrder.Id}."
                    );
                    return;
                }
                if (!test)
                {
                    long sellOrderId;
                    bool sellSuccess;
                    string? sellError = null;

                    if (config.UseMarginCross && _httpClientFactory != null)
                    {
                        // Margin Cross sell with AUTO_REPAY (ขายพร้อมชำระหนี้)
                        var marginSell = await PlaceMarginOrderAsync(config, symbol, isBuy: false, 0, quantity: coinQuantityToSell);
                        sellSuccess = marginSell.success;
                        sellOrderId = marginSell.orderId;
                        sellError = marginSell.error;
                    }
                    else
                    {
                        var sellOrder = await restClient.SpotApi.Trading.PlaceOrderAsync(
                            symbol: symbol,
                            side: OrderSide.Sell,
                            type: SpotOrderType.Market,
                            quantity: coinQuantityToSell);
                        sellSuccess = sellOrder.Success;
                        sellOrderId = sellSuccess ? sellOrder.Data.Id : 0;
                        sellError = sellOrder.Error?.Message;
                    }

                    if (!sellSuccess)
                    {
                        if (isLastWaitingOrder && IsQuantityTooLowError(sellError))
                        {
                            var forcedOrder = await context.DbOrders.FindAsync(orderToSell.Id);
                            if (forcedOrder != null)
                            {
                                await ForceMarkOrderAsSoldAsync(
                                    context,
                                    forcedOrder,
                                    config,
                                    currentPrice,
                                    coinQuantityToSell,
                                    $"Forced close: Binance rejected final sell order due to quantity constraint ({sellError ?? "unknown reason"})."
                                );
                            }
                        }
                        else if (_discordService != null)
                        {
                            await _discordService.LogErrorAsync(
                                config.DisCord_Hook1,
                                config.DisCord_Hook2,
                                $"Sell order failed for {symbol}",
                                sellError ?? "Unknown error"
                            );
                        }
                        return;
                    }

                    var freshDbOrder = await context.DbOrders.FindAsync(orderToSell.Id);
                    if (freshDbOrder == null || freshDbOrder.Status != "WAITING_SELL")
                    {
                        if (_discordService != null)
                        {
                            await _discordService.LogErrorAsync(
                                config.DisCord_Hook1,
                                config.DisCord_Hook2,
                                $"Sell order conflict for {symbol}",
                                $"Order {orderToSell.Id} was already sold. Binance Order ID: {sellOrderId}"
                            );
                        }
                        return;
                    }

                    try
                    {
                        freshDbOrder.OrderSellID = sellOrderId.ToString();
                        freshDbOrder.PriceSellActual = currentPrice;
                        freshDbOrder.DateSell = DateTime.UtcNow;
                        freshDbOrder.Status = "SOLD";

                        if (freshDbOrder.PriceBuy.HasValue)
                        {
                            // ProfitLoss_USDT = (PriceSellActual - PriceBuy) × CoinQuantity
                            freshDbOrder.ProfitLoss = (currentPrice - freshDbOrder.PriceBuy.Value) * coinQuantityToSell;
                        }

                        var saveResult = await context.SaveChangesAsync();


                        if (saveResult > 0)
                        {
                            lock (_lockObject)
                            {
                                _orderCache.RemoveAll(o => o.Id == orderToSell.Id);
                            }

                            _lastSellTime = DateTime.UtcNow;

                            _logger.LogInformation($"Sell order executed: {sellOrderId} at {currentPrice}, Profit: {freshDbOrder.ProfitLoss}");

                            if (_pauseBuyDueToInsufficientBalance)
                            {
                                bool resumed = false;
                                lock (_lockObject)
                                {
                                    if (_buyPauseLocked)
                                    {
                                        _logger.LogInformation("Sell completed but buy pause stays ON (pause lock is active).");
                                    }
                                    else
                                    {
                                        _pauseBuyDueToInsufficientBalance = false;
                                        _hasLoggedMarginLevelPause = false;
                                        resumed = true;
                                    }
                                }
                                if (resumed)
                                    _logger.LogInformation("Buy logic resumed: A sell completed after insufficient balance pause.");
                            }

                            if (_discordService != null)
                            {
                                await _discordService.LogSellAsync(
                                    config.DisCord_Hook1,
                                    config.DisCord_Hook2,
                                    symbol,
                                    currentPrice,
                                    coinQuantityToSell,
                                    freshDbOrder.ProfitLoss,
                                    sellOrderId.ToString()
                                );
                            }
                        }
                        else
                        {
                            if (_discordService != null)
                            {
                                await _discordService.LogErrorAsync(
                                    config.DisCord_Hook1,
                                    config.DisCord_Hook2,
                                    $"Failed to save sell order for {symbol}",
                                    $"Order {orderToSell.Id} - Binance Order ID: {sellOrderId}, Save result: {saveResult}"
                                );
                            }
                        }

                    }
                    catch (Exception saveEx)
                    {
                        if (_discordService != null)
                        {
                            await _discordService.LogErrorAsync(
                                config.DisCord_Hook1,
                                config.DisCord_Hook2,
                                $"Error saving sell order for {symbol}",
                                $"Order {orderToSell.Id} - Binance Order ID: {sellOrderId}, Error: {saveEx.Message}"
                            );
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (_discordService != null && config != null)
                {
                    await _discordService.LogErrorAsync(
                        config.DisCord_Hook1,
                        config.DisCord_Hook2,
                        $"Error in CheckAndSellAsync for {config.SYMBOL}",
                        ex.Message
                    );
                }
            }
            finally
            {
                if (semaphoreAcquired)
                {
                    _sellSemaphore.Release();
                }
            }
        }

        // หาจุดกึ่งกลางจุดขาย
        private async Task<decimal?> CheckBuy_SOLD(ApplicationDbContext context, DbSetting config, decimal lastActionSOLD)
        {
            decimal? NexbuyDefaul = lastActionSOLD - (lastActionSOLD * config.PERCEN_BUY / 100);
            decimal? future_Sell = NexbuyDefaul + (NexbuyDefaul / 100 * config.PERCEN_SELL);
            decimal? NexBuy_Final = null;

            // -------------------------
            // BottomPriceSell (< LastActionSOLD)
            // SELECT*
            // FROM db_Order
            // WHERE Setting_ID = 9
            //   AND Status = 'WAITING_SELL'
            //   AND PriceWaitSell IS NOT NULL
            //   AND PriceWaitSell > 1.892
            // ORDER BY PriceWaitSell ASC
            // LIMIT 1
            // 
            // --Buttom < DESC = 1.8907645 DESC
            // -- * 1.892
            // --TOP > ASC = 1.895323
            // -------------------------
            while (true)
            {
                if (_isSold_Price != null)
                {
                    future_Sell = _isSold_Price;
                }
                decimal? topPriceSell = context.DbOrders
                    .Where(o =>
                        o.Setting_ID == config.Id &&
                        o.Status == "WAITING_SELL" &&
                        o.PriceWaitSell.HasValue &&
                        o.PriceWaitSell > future_Sell)
                    .AsEnumerable()                  // 🔥 สำคัญมาก
                    .OrderBy(o => o.PriceWaitSell)
                    .Select(o => o.PriceWaitSell)
                    .FirstOrDefault();

                // -------------------------
                // TopPriceSell (> LastActionSOLD)
                // -------------------------
                decimal? bottomPriceSell = context.DbOrders
                    .Where(o =>
                        o.Setting_ID == config.Id &&
                        o.Status == "WAITING_SELL" &&
                        o.PriceWaitSell.HasValue &&
                        o.PriceWaitSell < future_Sell)
                    .AsEnumerable()
                     .OrderByDescending(o => o.PriceWaitSell)
                    .Select(o => o.PriceWaitSell)
                    .FirstOrDefault();

                // -------------------------
                // Validate data
                // -------------------------
                if (topPriceSell.HasValue && !bottomPriceSell.HasValue)
                {
                    decimal? priceunder = topPriceSell.Value * 0.999m;
                    return priceunder - (priceunder / 100 * config.PERCEN_SELL);
                }
                else
                if (!bottomPriceSell.HasValue || !topPriceSell.HasValue)
                {
                    return NexbuyDefaul;
                }
                decimal? scale = 0.1m;

                // -------------------------
                // Calculate sell_between
                // -------------------------
                decimal? sellBetween = bottomPriceSell.Value + ((topPriceSell.Value - bottomPriceSell.Value) / 2m);

                // -------------------------
                // 0.2% threshold เปอร์เซ็นต์ (%) = ((topPriceSell.Value - sellBetween ) / sellBetween) * 100;
                // -------------------------
                decimal? percent02 = ((topPriceSell.Value - sellBetween) / sellBetween) * 100;
                if (percent02 >= scale)
                {
                    decimal? NexBuy_ = topPriceSell.Value * 0.999m;
                    NexBuy_Final = NexBuy_ - (NexBuy_ * config.PERCEN_SELL / 100);
                    lock (_lockObject)
                    {
                        _isSold_Price = null;
                    }
                    break;
                }
                else
                {
                    future_Sell = bottomPriceSell.Value * 0.999m;
                    // Update _isSold_Price in real-time (thread-safe)
                    lock (_lockObject)
                    {
                        _isSold_Price = future_Sell;
                    }
                }

            }

            return NexBuy_Final;
        }

        private async Task<decimal?> CheckBuy_waillsell(ApplicationDbContext context, DbSetting config, decimal lastActionBuy)
        {
            //*****************************************
            //**
            //**    this Last BUY
            //**
            //*****************************************

            bool hasSoldInLast3 = await context.DbOrders.Where(o => o.Setting_ID == config.Id &&
                                                                   (o.DateBuy != null || o.DateSell != null))
                                                                   .OrderByDescending(o => o.DateSell ?? o.DateBuy)
                                                                   .Take(3)
                                                                   .AnyAsync(o => o.Status == "SOLD");
            decimal? NexbuyDefaul = lastActionBuy - (lastActionBuy * config.PERCEN_BUY / 100);
            decimal? future_Sell = NexbuyDefaul + (NexbuyDefaul / 100 * config.PERCEN_SELL);

            if (!hasSoldInLast3)
            {
                return NexbuyDefaul;
            }
            decimal? NexBuy_Final = null;

            //**************************************************
            // if 3 Last Order Status = SOLD ให้ทำการหาจุดขาย เฉลี่ย 
            //**************************************************
            while (true)
            {
                if (_isSold_Price != null)
                {
                    future_Sell = _isSold_Price;
                }
                #region 
                // -------------------------
                // BottomPriceSell (< lastActionBuy)
                // SELECT*
                // FROM db_Order
                // WHERE Setting_ID = 9
                //   AND Status = 'WAITING_SELL'
                //   AND PriceWaitSell IS NOT NULL
                //   AND PriceWaitSell > 1.892
                // ORDER BY PriceWaitSell ASC
                // LIMIT 1
                // 
                // 
                // --Buttom < DESC = 1.8907645 DESC
                // -- * 1.892
                // --TOP > ASC = 1.895323
                // จาก บนถึงล่าง ห่าง x %
                // สูตร “ลดลงกี่ %” (A → B)
                // ใช้เมื่อ B < A
                // %ลด = (A − B) ÷ A × 100
                // -------------------------
                #endregion

                decimal? topPriceSell = context.DbOrders.Where(o =>
                                                            o.Setting_ID == config.Id &&
                                                            o.Status == "WAITING_SELL" &&
                                                            o.PriceWaitSell.HasValue &&
                                                            o.PriceWaitSell > future_Sell)
                                                        .AsEnumerable()                  // 🔥 สำคัญมาก
                                                        .OrderBy(o => o.PriceWaitSell)
                                                        .Select(o => o.PriceWaitSell)
                                                        .FirstOrDefault();
                decimal? bottomPriceSells = context.DbOrders.Where(o =>
                                                                o.Setting_ID == config.Id &&
                                                                o.Status == "WAITING_SELL" &&
                                                                o.PriceWaitSell.HasValue &&
                                                                o.PriceWaitSell < future_Sell)
                                                            .AsEnumerable()                  // 🔥 สำคัญมาก
                                                            .OrderByDescending(o => o.PriceWaitSell)
                                                            .Select(o => o.PriceWaitSell)
                                                            .FirstOrDefault();
                // Validate data
                if (topPriceSell.HasValue && !bottomPriceSells.HasValue)
                {
                    decimal? priceunder = topPriceSell.Value * 0.999m;
                    return priceunder - (priceunder / 100 * config.PERCEN_SELL);
                }
                else if (!bottomPriceSells.HasValue || !topPriceSell.HasValue)
                {
                    return NexbuyDefaul;
                }

                decimal? scale = 0.1m;
                decimal? sellBetween = bottomPriceSells.Value + ((topPriceSell.Value - bottomPriceSells.Value) / 2m);

                // -------------------------
                // 0.2% threshold เปอร์เซ็นต์ (%) = ((topPriceSell.Value - sellBetween ) / sellBetween) * 100;
                // -------------------------
                decimal? percent02 = ((topPriceSell.Value - sellBetween) / sellBetween) * 100;
                if (percent02 >= scale)
                {
                    //decimal? NexSell_Final = (topPriceSell.Value - bottomPriceSells.Value) / scale;
                    decimal? NexBuy_ = topPriceSell.Value * 0.999m;
                    NexBuy_Final = NexBuy_ - (NexBuy_ * config.PERCEN_SELL / 100);
                    lock (_lockObject)
                    {
                        _isSold_Price = null;
                    }
                    break;
                }
                else
                {
                    future_Sell = bottomPriceSells.Value * 0.999m;
                    // Update _isSold_Price in real-time (thread-safe)
                    lock (_lockObject)
                    {
                        _isSold_Price = future_Sell;
                    }
                }

            }
            return NexBuy_Final;

        }

        private string GetBaseAssetFromSymbol(string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol))
            {
                return symbol;
            }

            var knownQuotes = new[] { "USDT", "BUSD", "USDC", "BTC", "ETH", "BNB", "TRY", "EUR", "GBP", "AUD" };
            foreach (var quote in knownQuotes)
            {
                if (symbol.EndsWith(quote, StringComparison.OrdinalIgnoreCase))
                {
                    return symbol.Substring(0, symbol.Length - quote.Length);
                }
            }

            return symbol.Length > 3 ? symbol.Substring(0, symbol.Length - 3) : symbol;
        }

        private bool IsQuantityTooLowError(string? message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return false;
            }

            var normalized = message.ToLowerInvariant();
            return normalized.Contains("insufficient") ||
                   normalized.Contains("lot size") ||
                   normalized.Contains("notional") ||
                   normalized.Contains("min");
        }

        private async Task ForceMarkOrderAsSoldAsync(ApplicationDbContext context, DbOrder order, DbSetting config, decimal currentPrice, decimal coinQuantityUsed, string reason)
        {
            try
            {
                order.PriceSellActual = currentPrice;
                order.DateSell = DateTime.UtcNow;
                order.Status = "SOLD";
                order.OrderSellID ??= $"FORCED_CLOSE_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";

                if (order.PriceBuy.HasValue)
                {
                    // ProfitLoss_USDT = (PriceSellActual - PriceBuy) × CoinQuantity
                    // Use coinQuantityUsed if > 0, otherwise use order's CoinQuantity
                    var quantity = coinQuantityUsed > 0 ? coinQuantityUsed : (order.CoinQuantity ?? order.Quantity ?? 0);
                    order.ProfitLoss = (currentPrice - order.PriceBuy.Value) * quantity;
                }

                var saveResult = await context.SaveChangesAsync();

             

                if (saveResult > 0)
                {
                    lock (_lockObject)
                    {
                        _orderCache.RemoveAll(o => o.Id == order.Id);
                    }

                    _lastSellTime = DateTime.UtcNow;

                    if (_pauseBuyDueToInsufficientBalance)
                    {
                        lock (_lockObject)
                        {
                            if (_buyPauseLocked)
                            {
                                _logger.LogInformation("Force-sold completed but buy pause stays ON (pause lock is active).");
                            }
                            else
                            {
                                _pauseBuyDueToInsufficientBalance = false;
                                _hasLoggedMarginLevelPause = false;
                            }
                        }
                    }

                    if (_discordService != null)
                    {
                        await _discordService.LogSellAsync(
                            config.DisCord_Hook1,
                            config.DisCord_Hook2,
                            order.Symbol ?? config.SYMBOL!,
                            currentPrice,
                            coinQuantityUsed,
                            order.ProfitLoss,
                            order.OrderSellID);

                        await _discordService.LogErrorAsync(
                            config.DisCord_Hook1,
                            config.DisCord_Hook2,
                            $"Forced sell completion for {order.Symbol ?? config.SYMBOL!}",
                            reason);
                    }
                }
            }
            catch (Exception ex)
            {
                if (_discordService != null)
                {
                    await _discordService.LogErrorAsync(
                        config.DisCord_Hook1,
                        config.DisCord_Hook2,
                        $"Error forcing sell completion for {order.Symbol ?? config.SYMBOL!}",
                        ex.Message);
                }
            }
        }

        private async Task ReloadOrderCacheAsync(ApplicationDbContext context, int settingId)
        {
            try
            {
                // SQLite doesn't support decimal in ORDER BY, so we order in memory after fetching
                // SQLite ไม่รองรับ decimal ใน ORDER BY ดังนั้นเราจะเรียงใน memory หลังจากดึงข้อมูล
                var orders = await context.DbOrders
                    .Where(o => o.Setting_ID == settingId && o.Status == "WAITING_SELL" && o.PriceWaitSell.HasValue)
                    .ToListAsync();

                orders = orders
                    .OrderBy(o => o.PriceWaitSell)
                    .Take(20)
                    .ToList();

                lock (_lockObject)
                {
                    _orderCache = orders
                        .Where(o => o.PriceWaitSell.HasValue)
                        .Select(o => new OrderCache
                        {
                            Id = o.Id,
                            OrderBuyID = o.OrderBuyID,
                            PriceBuy = o.PriceBuy,
                            PriceWaitSell = o.PriceWaitSell!.Value,
                            Setting_ID = o.Setting_ID,
                            Status = o.Status,
                            Symbol = o.Symbol
                        }).ToList();
                }

                _logger.LogDebug($"Order cache reloaded: {orders.Count} orders");
            }
            catch (Exception ex)
            {
                // No logging to save RAM/CPU (silent failure for cache reload)
                // ไม่ log เพื่อประหยัด RAM/CPU (ล้มเหลวเงียบๆ สำหรับการ reload cache)
            }
        }



        private BinanceRestClient CreateBinanceClient(DbSetting config)
        {
            return new BinanceRestClient(options =>
            {
                options.ApiCredentials = new ApiCredentials(config.API_KEY!, config.API_SECRET!);
            });
        }

        private static bool IsBorrowBannedError(string? errorBody)
        {
            return TryParseBinanceError(errorBody, out var code, out _) && code == BinanceBorrowBannedErrorCode;
        }

        private static bool TryParseBinanceError(string? errorBody, out int code, out string? msg)
        {
            code = 0;
            msg = null;
            if (string.IsNullOrWhiteSpace(errorBody))
                return false;

            try
            {
                using var doc = JsonDocument.Parse(errorBody);
                if (!doc.RootElement.TryGetProperty("code", out var codeEl))
                    return false;

                code = codeEl.ValueKind == JsonValueKind.Number
                    ? codeEl.GetInt32()
                    : (int.TryParse(codeEl.GetString(), out var parsed) ? parsed : 0);

                if (doc.RootElement.TryGetProperty("msg", out var msgEl))
                    msg = msgEl.GetString();

                return code != 0;
            }
            catch
            {
                return false;
            }
        }

        private async Task HandleBorrowBannedOnBuyAsync(DbSetting config, string symbol, string? errorBody)
        {
            TryParseBinanceError(errorBody, out _, out var msg);
            var reason = msg ?? "Borrow is banned for this asset.";
            var status =
                $"Buy paused: Binance ไม่อนุญาตให้ยืมสินทรัพย์ (error {BinanceBorrowBannedErrorCode}). " +
                $"สาเหตุ: {reason}. ระบบจะเช็ก /sapi/v1/margin/allAssets ทุก 2 นาที และจะ Resume ซื้อเมื่อ USDT.isBorrowable = true.";

            lock (_lockObject)
            {
                _pauseBuyDueToBorrowBanned = true;
                _borrowBanStatusMessage = status;
                _lastBorrowableCheckUtc = DateTime.MinValue; // allow immediate first poll on next cycle
            }

            _logger.LogWarning("{Status} Raw={Raw}", status, errorBody);

            if (_discordService != null)
            {
                await _discordService.LogBorrowBannedAlertAsync(
                    config.DisCord_Hook1,
                    config.DisCord_Hook2,
                    symbol,
                    status,
                    errorBody,
                    config.Id.ToString(),
                    resumed: false);
            }
        }

        /// <summary>
        /// While buy is paused due to borrow ban, poll Binance margin allAssets every 2 minutes.
        /// Resume buy only when USDT isBorrowable == true; otherwise send a clear error status.
        /// </summary>
        private async Task PollBorrowableAndMaybeResumeAsync(DbSetting config)
        {
            var now = DateTime.UtcNow;
            lock (_lockObject)
            {
                if (!_pauseBuyDueToBorrowBanned)
                    return;
                if (_lastBorrowableCheckUtc != DateTime.MinValue && now - _lastBorrowableCheckUtc < BorrowableCheckInterval)
                    return;
                _lastBorrowableCheckUtc = now;
            }

            try
            {
                var (ok, statuses, error) = await GetMarginAssetBorrowStatusAsync(config);
                if (!ok || statuses == null)
                {
                    var failMsg =
                        $"Buy ยัง Pause (Binance ไม่ให้ยืม): เช็ก allAssets ไม่สำเร็จ — {error ?? "unknown error"}. จะลองใหม่ใน 2 นาที.";
                    lock (_lockObject)
                    {
                        _borrowBanStatusMessage = failMsg;
                    }
                    _logger.LogWarning(failMsg);
                    if (_discordService != null)
                    {
                        await _discordService.LogBorrowBannedAlertAsync(
                            config.DisCord_Hook1,
                            config.DisCord_Hook2,
                            config.SYMBOL,
                            failMsg,
                            null,
                            config.Id.ToString(),
                            resumed: false);
                    }
                    return;
                }

                var usdtBorrowable = statuses.TryGetValue("USDT", out var usdt) && usdt;
                var summaryLines = BorrowWatchAssets
                    .Select(a =>
                    {
                        var known = statuses.TryGetValue(a, out var b);
                        return $"{a} isBorrowable={(known ? b.ToString() : "N/A")}";
                    });
                var assetSummary = string.Join(" | ", summaryLines);

                if (usdtBorrowable)
                {
                    var resumeMsg =
                        $"Buy resumed: Binance อนุญาตให้ยืม USDT แล้ว (USDT.isBorrowable=true). กลับไปซื้อขายปกติ. [{assetSummary}]";
                    lock (_lockObject)
                    {
                        _pauseBuyDueToBorrowBanned = false;
                        _borrowBanStatusMessage = resumeMsg;
                    }
                    _logger.LogInformation(resumeMsg);
                    if (_discordService != null)
                    {
                        await _discordService.LogBorrowBannedAlertAsync(
                            config.DisCord_Hook1,
                            config.DisCord_Hook2,
                            config.SYMBOL,
                            resumeMsg,
                            assetSummary,
                            config.Id.ToString(),
                            resumed: true);
                    }
                }
                else
                {
                    var stillBannedMsg =
                        $"Buy ยัง Pause: Binance ยังไม่ให้ยืม USDT (USDT.isBorrowable=false). " +
                        $"สาเหตุที่ pause เดิมคือ error {BinanceBorrowBannedErrorCode} Borrow is banned for this asset. " +
                        $"สถานะสินทรัพย์: {assetSummary}. จะเช็กใหม่ทุก 2 นาที.";
                    lock (_lockObject)
                    {
                        _borrowBanStatusMessage = stillBannedMsg;
                    }
                    _logger.LogWarning(stillBannedMsg);
                    if (_discordService != null)
                    {
                        await _discordService.LogBorrowBannedAlertAsync(
                            config.DisCord_Hook1,
                            config.DisCord_Hook2,
                            config.SYMBOL,
                            stillBannedMsg,
                            assetSummary,
                            config.Id.ToString(),
                            resumed: false);
                    }
                }
            }
            catch (Exception ex)
            {
                var exMsg = $"Buy ยัง Pause (borrow ban): เช็ก allAssets error — {ex.Message}";
                lock (_lockObject)
                {
                    _borrowBanStatusMessage = exMsg;
                }
                _logger.LogWarning(ex, "Failed to poll margin allAssets for borrowable status.");
            }
        }

        /// <summary>GET /sapi/v1/margin/allAssets — returns isBorrowable map for watched assets.</summary>
        private async Task<(bool success, Dictionary<string, bool>? statuses, string? error)> GetMarginAssetBorrowStatusAsync(DbSetting config)
        {
            if (_httpClientFactory == null)
                return (false, null, "HttpClientFactory missing");

            var httpClient = _httpClientFactory.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{BinanceMarginBaseUrl}/sapi/v1/margin/allAssets");
            if (!string.IsNullOrEmpty(config.API_KEY))
                request.Headers.TryAddWithoutValidation("X-MBX-APIKEY", config.API_KEY);

            var response = await httpClient.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
                return (false, null, body ?? response.ReasonPhrase);

            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    return (false, null, "Unexpected allAssets response (not array)");

                var watch = new HashSet<string>(BorrowWatchAssets, StringComparer.OrdinalIgnoreCase);
                var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var name = item.TryGetProperty("assetName", out var nameEl) ? nameEl.GetString() : null;
                    if (string.IsNullOrEmpty(name) || !watch.Contains(name))
                        continue;

                    bool isBorrowable = false;
                    if (item.TryGetProperty("isBorrowable", out var borrowEl))
                    {
                        isBorrowable = borrowEl.ValueKind switch
                        {
                            JsonValueKind.True => true,
                            JsonValueKind.False => false,
                            JsonValueKind.String => bool.TryParse(borrowEl.GetString(), out var b) && b,
                            _ => false
                        };
                    }

                    result[name.ToUpperInvariant()] = isBorrowable;
                }

                return (true, result, null);
            }
            catch (Exception ex)
            {
                return (false, null, $"Parse allAssets failed: {ex.Message}");
            }
        }

        /// <summary>Place cross margin order (buy: MARGIN_BUY, sell: AUTO_REPAY). Returns (success, orderId, executedQty, origQty, error).</summary>
        private async Task<(bool success, long orderId, decimal executedQty, decimal origQty, string? error)> PlaceMarginOrderAsync(
            DbSetting config, string symbol, bool isBuy, decimal quoteOrderQty, decimal? quantity = null)
        {
            if (string.IsNullOrEmpty(config.API_KEY) || string.IsNullOrEmpty(config.API_SECRET) || _httpClientFactory == null)
                return (false, 0, 0, 0, "Margin order: API key or HttpClientFactory missing");

            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var sideEffectType = isBuy ? "MARGIN_BUY" : "AUTO_REPAY";
            var query = new List<string>
            {
                $"symbol={Uri.EscapeDataString(symbol)}",
                $"side={(isBuy ? "BUY" : "SELL")}",
                "type=MARKET",
                $"sideEffectType={sideEffectType}",
                $"timestamp={timestamp}"
            };
            if (isBuy)
                query.Add($"quoteOrderQty={quoteOrderQty.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
            else if (quantity.HasValue)
                query.Add($"quantity={quantity.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}");

            var queryString = string.Join("&", query);
            var signature = SignHmacSha256(config.API_SECRET!, queryString);
            var url = $"{BinanceMarginBaseUrl}/sapi/v1/margin/order?{queryString}&signature={signature}";

            var httpClient = _httpClientFactory.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.Add("X-MBX-APIKEY", config.API_KEY);
            request.Content = new StringContent("", Encoding.UTF8, "application/x-www-form-urlencoded");

            var response = await httpClient.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
                return (false, 0, 0, 0, body ?? response.ReasonPhrase);

            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var orderId = root.TryGetProperty("orderId", out var o) ? o.GetInt64() : 0;
                var executedQty = root.TryGetProperty("executedQty", out var eq) ? ParseDecimal(eq) : 0;
                var origQty = root.TryGetProperty("origQty", out var oq) ? ParseDecimal(oq) : (root.TryGetProperty("origQuoteOrderQty", out var oqq) ? ParseDecimal(oqq) : 0);
                return (true, orderId, executedQty, origQty, null);
            }
            catch
            {
                return (false, 0, 0, 0, body);
            }
        }

        private static decimal ParseDecimal(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                var s = el.GetString();
                return decimal.TryParse(s, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
            }
            if (el.ValueKind == JsonValueKind.Number)
                return el.GetDecimal();
            return 0;
        }

        private static string SignHmacSha256(string secret, string message)
        {
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
            var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(message));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Background service is managed by Start/Stop methods
            await Task.CompletedTask;
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            await StopAsync();
            await base.StopAsync(cancellationToken);
        }
        #endregion
        /// <summary>
        /// Calculate coin quantity from USD amount
        /// คำนวณจำนวน Coin จากจำนวนเงิน USD
        /// </summary>
        private decimal CalculateCoinQuantity(decimal usdAmount, decimal currentPrice, string symbol)
        {
            // Calculate base quantity
            // คำนวณจำนวนพื้นฐาน
            var quantity = usdAmount / currentPrice;

            // Round down to appropriate decimal places based on symbol
            // ปัดเศษลงตามตำแหน่งทศนิยมที่เหมาะสมตามสัญลักษณ์
            // Most coins use 8 decimal places, but we'll use a safe default
            // เหรียญส่วนใหญ่ใช้ 8 ตำแหน่งทศนิยม แต่เราจะใช้ค่าเริ่มต้นที่ปลอดภัย
            var decimals = 4;

            // Round down to avoid exceeding available balance
            // ปัดเศษลงเพื่อหลีกเลี่ยงการเกินยอดคงเหลือ
            var multiplier = (decimal)Math.Pow(10, decimals);
            quantity = Math.Floor(quantity * multiplier) / multiplier;

            return quantity;
        }

    }
    #region class
    public class OrderCache
    {
        public int Id { get; set; }
        public string? OrderBuyID { get; set; }
        public decimal? PriceBuy { get; set; }
        public decimal PriceWaitSell { get; set; }
        public int Setting_ID { get; set; }
        public string Status { get; set; } = string.Empty;
        public string? Symbol { get; set; }
    }
    #endregion



}


