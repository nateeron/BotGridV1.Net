using Binance.Net.Clients;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using BotGridV1.Services;
using BotGridV1.Models.Binace;
using BotGridV1.Models.SQLite;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.SignalR;
using BotGridV1.Hubs;
using Binance.Net.Enums;
using CryptoExchange.Net.Authentication;

namespace BotGridV1.Controllers
{
    [Route("api/[controller]/[Action]")]
    [ApiController]
    public class BotWorkerController : ControllerBase
    {
        private readonly BotWorkerService _botWorkerService;
        private readonly ILogger<BotWorkerController> _logger;
        private readonly IServiceProvider _serviceProvider;
        private readonly IHubContext<OrderHub> _hubContext;
        private BinanceSocketClient? _socketClient;
        private Dictionary<string, System.Threading.CancellationTokenSource> _subscriptions = new();

        public BotWorkerController(
            BotWorkerService botWorkerService, 
            ILogger<BotWorkerController> logger, 
            IServiceProvider serviceProvider,
            IHubContext<OrderHub> hubContext)
        {
            _botWorkerService = botWorkerService;
            _logger = logger;
            _serviceProvider = serviceProvider;
            _hubContext = hubContext;
        }

        /// <summary>
        /// Get real-time price using WebSocket for Spot API
        /// </summary>
        [HttpPost]
        public async Task<IActionResult> GetPriceRealtime(req_GetPriceRealtime req)
        {
            try
            {
                var symbol = req.Symbol ?? "XRPUSDT";

                // Cancel existing subscription for this symbol if any
                if (_subscriptions.ContainsKey(symbol))
                {
                    _subscriptions[symbol].Cancel();
                    _subscriptions.Remove(symbol);
                }

                _socketClient = new BinanceSocketClient();
                var cts = new System.Threading.CancellationTokenSource();
                _subscriptions[symbol] = cts;

                var sub = await _socketClient.SpotApi.ExchangeData.SubscribeToTradeUpdatesAsync(
                    symbol,
                    data =>
                    {
                        // This will be called on each trade update
                        // In a real scenario, you might want to use SignalR or similar for real-time updates to client
                        Console.WriteLine($"[{data.Data.Symbol}] Price: {data.Data.Price}  Qty:{data.Data.Quantity}  Time:{data.Data.TradeTime}");
                    },
                    cts.Token);

                if (!sub.Success)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = $"Subscription failed: {sub.Error?.Message}"
                    });
                }

                return Ok(new
                {
                    success = true,
                    message = $"Subscribed to real-time price updates for {symbol}",
                    symbol = symbol
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in GetPriceRealtime");
                return StatusCode(500, new
                {
                    success = false,
                    message = ex.Message
                });
            }
        }

        /// <summary>
        /// Start the bot worker
        /// </summary>
        [HttpPost]
        public async Task<IActionResult> Start(req_StartBot req)
        {
            try
            {
                // Check if bot is already running
                if (_botWorkerService.IsRunning)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Bot worker is already running",
                        status = "RUNNING",
                        error = "Bot is already started. Please stop it first."
                    });
                }

                // Validate configuration before starting
                using var scope = _serviceProvider.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await context.Database.EnsureCreatedAsync();

                var config = req.ConfigId.HasValue
                    ? await context.DbSettings.FindAsync(req.ConfigId.Value)
                    : await context.DbSettings.FirstOrDefaultAsync();

                var validationErrors = new List<string>();

                if (config == null)
                {
                    validationErrors.Add("Configuration not found. Please create a configuration first.");
                }
                else
                {
                    if (string.IsNullOrEmpty(config.API_KEY))
                    {
                        validationErrors.Add("API_KEY is missing in configuration");
                    }

                    if (string.IsNullOrEmpty(config.API_SECRET))
                    {
                        validationErrors.Add("API_SECRET is missing in configuration");
                    }

                    if (string.IsNullOrEmpty(config.SYMBOL))
                    {
                        validationErrors.Add("SYMBOL is missing in configuration");
                    }

                    if (!config.BuyAmountUSD.HasValue || config.BuyAmountUSD.Value <= 0)
                    {
                        validationErrors.Add("BuyAmountUSD is not configured or invalid");
                    }
                }

                if (validationErrors.Any())
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Configuration validation failed",
                        status = "STOPPED",
                        errors = validationErrors,
                        configId = req.ConfigId,
                        suggestion = "Please check your configuration using GET /api/SQLite/GetById or create/update using POST /api/SQLite/CreateSetting or POST /api/SQLite/Update"
                    });
                }

                // Try to start the bot
                var result = await _botWorkerService.StartAsync(req.ConfigId);

                if (result)
                {
                    return Ok(new
                    {
                        success = true,
                        message = "Bot worker started successfully",
                        status = "RUNNING",
                        configId = config!.Id,
                        symbol = config.SYMBOL
                    });
                }
                else
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Failed to start bot worker. Possible causes: WebSocket connection failed, invalid API credentials, or network issues.",
                        status = "STOPPED",
                        configId = config!.Id,
                        symbol = config.SYMBOL,
                        suggestion = "Check logs for detailed error messages. Verify API credentials and network connectivity."
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error starting bot worker");
                return StatusCode(500, new
                {
                    success = false,
                    message = ex.Message,
                    status = "ERROR"
                });
            }
        }

      
        /// <summary>
        /// Check bot worker status
        /// </summary>
        [HttpPost]
        public IActionResult CheckStatus()
        {
            try
            {
                var isRunning = _botWorkerService.IsRunning;

                return Ok(new
                {
                    success = true,
                    status = isRunning ? "RUNNING" : "STOPPED",
                    isRunning = isRunning,
                    message = isRunning ? "Bot worker is running" : "Bot worker is stopped"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking bot worker status");
                return StatusCode(500, new
                {
                    success = false,
                    message = ex.Message,
                    status = "ERROR"
                });
            }
        }

        /// <summary>
        /// Stop the bot worker
        /// </summary>
        [HttpPost]
        public async Task<IActionResult> Stop()
        {
            try
            {
                await _botWorkerService.StopAsync();

                // Cancel all price subscriptions
                foreach (var subscription in _subscriptions.Values)
                {
                    subscription.Cancel();
                }
                _subscriptions.Clear();

                if (_socketClient != null)
                {
                    _socketClient.Dispose();
                    _socketClient = null;
                }

                return Ok(new
                {
                    success = true,
                    message = "Bot worker stopped successfully",
                    status = "STOPPED"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error stopping bot worker");
                return StatusCode(500, new
                {
                    success = false,
                    message = ex.Message,
                    status = "ERROR"
                });
            }
        }

        /// <summary>
        /// Get current trading mode: Spot or MarginCross (same config as Start/Stop).
        /// </summary>
        [HttpPost]
        public async Task<IActionResult> GetTradingMode(req_SwitchTradingMode req)
        {
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await context.Database.EnsureCreatedAsync();
                await EnsureMarginCrossColumnAsync(context);

                var config = req.ConfigId.HasValue
                    ? await context.DbSettings.FindAsync(req.ConfigId.Value)
                    : await context.DbSettings.FirstOrDefaultAsync();

                if (config == null)
                {
                    return BadRequest(new res_SwitchTradingMode
                    {
                        Success = false,
                        Message = "Configuration not found",
                        Mode = "Spot"
                    });
                }

                var mode = config.UseMarginCross ? "MarginCross" : "Spot";
                return Ok(new res_SwitchTradingMode
                {
                    Success = true,
                    Message = $"Trading mode: {mode}",
                    Mode = mode,
                    ConfigId = config.Id
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting trading mode");
                return StatusCode(500, new res_SwitchTradingMode
                {
                    Success = false,
                    Message = ex.Message,
                    Mode = "Spot"
                });
            }
        }

        /// <summary>
        /// Switch trading mode: Spot or MarginCross. Works like Start/Stop (updates config; if bot is running, config is refreshed).
        /// </summary>
        [HttpPost]
        public async Task<IActionResult> SwitchTradingMode(req_SwitchTradingMode req)
        {
            try
            {
                var mode = (req.Mode ?? "").Trim();
                if (mode != "Spot" && mode != "MarginCross")
                {
                    return BadRequest(new res_SwitchTradingMode
                    {
                        Success = false,
                        Message = "Mode must be 'Spot' or 'MarginCross'",
                        Mode = "Spot"
                    });
                }

                using var scope = _serviceProvider.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await context.Database.EnsureCreatedAsync();
                await EnsureMarginCrossColumnAsync(context);

                var config = req.ConfigId.HasValue
                    ? await context.DbSettings.FindAsync(req.ConfigId.Value)
                    : await context.DbSettings.FirstOrDefaultAsync();

                if (config == null)
                {
                    return BadRequest(new res_SwitchTradingMode
                    {
                        Success = false,
                        Message = "Configuration not found",
                        Mode = "Spot"
                    });
                }

                config.UseMarginCross = (mode == "MarginCross");
                await context.SaveChangesAsync();

                await _botWorkerService.RefreshConfigFromDbAsync(config.Id);

                var newMode = config.UseMarginCross ? "MarginCross" : "Spot";
                return Ok(new res_SwitchTradingMode
                {
                    Success = true,
                    Message = $"Trading mode set to {newMode}",
                    Mode = newMode,
                    ConfigId = config.Id
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error switching trading mode");
                return StatusCode(500, new res_SwitchTradingMode
                {
                    Success = false,
                    Message = ex.Message,
                    Mode = "Spot"
                });
            }
        }

        /// <summary>
        /// Buy Now - Execute a buy order immediately at market price
        /// </summary>
        [HttpPost]
        public async Task<IActionResult> BuyNow(req_BuyNow req)
        {
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await context.Database.EnsureCreatedAsync();

                // Get configuration
                var config = req.ConfigId.HasValue
                    ? await context.DbSettings.FindAsync(req.ConfigId.Value)
                    : await context.DbSettings.FirstOrDefaultAsync();

                if (config == null)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Configuration not found"
                    });
                }

                if (string.IsNullOrEmpty(config.API_KEY) || string.IsNullOrEmpty(config.API_SECRET))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "API credentials are missing in configuration"
                    });
                }

                var symbol = req.Symbol ?? config.SYMBOL;
                if (string.IsNullOrEmpty(symbol))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Symbol is required"
                    });
                }

                var buyAmountUSD = req.BuyAmountUSD ?? config.BuyAmountUSD ?? 0;
                if (buyAmountUSD <= 0)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "BuyAmountUSD must be greater than 0"
                    });
                }

                // Create Binance REST client
                var restClient = new BinanceRestClient(options =>
                {
                    options.ApiCredentials = new ApiCredentials(config.API_KEY, config.API_SECRET);
                });

                // Get current price
                var ticker = await restClient.SpotApi.ExchangeData.GetPriceAsync(symbol);
                if (!ticker.Success)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = $"Failed to get current price for {symbol}: {ticker.Error?.Message}"
                    });
                }

                var currentPrice = ticker.Data.Price;

                // Check balance
                var accountInfo = await restClient.SpotApi.Account.GetAccountInfoAsync();
                if (!accountInfo.Success)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = $"Failed to get account info: {accountInfo.Error?.Message}"
                    });
                }

                var usdtBalance = accountInfo.Data.Balances.FirstOrDefault(b => b.Asset == "USDT");
                if (usdtBalance == null || usdtBalance.Available < buyAmountUSD)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = $"Insufficient USDT balance. Required: {buyAmountUSD}, Available: {usdtBalance?.Available ?? 0}"
                    });
                }

                // Place market buy order
                var buyOrder = await restClient.SpotApi.Trading.PlaceOrderAsync(
                    symbol: symbol,
                    side: OrderSide.Buy,
                    type: SpotOrderType.Market,
                    quoteQuantity: buyAmountUSD);

                if (!buyOrder.Success)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = $"Buy order failed: {buyOrder.Error?.Message}",
                        error = buyOrder.Error?.ToString()
                    });
                }

                var actualCoinQuantity = buyOrder.Data.QuantityFilled > 0
                    ? buyOrder.Data.QuantityFilled
                    : buyOrder.Data.Quantity;

                // Calculate sell price with PERCEN_SELL
                var sellPrice = currentPrice + (currentPrice * config.PERCEN_SELL / 100m);

                // Create order record
                var dbOrder = new DbOrder
                {
                    Timestamp = DateTime.UtcNow,
                    OrderBuyID = buyOrder.Data.Id.ToString(),
                    PriceBuy = currentPrice,
                    PriceWaitSell = sellPrice,
                    DateBuy = DateTime.UtcNow,
                    Setting_ID = config.Id,
                    Status = "WAITING_SELL",
                    Symbol = symbol,
                    Quantity = actualCoinQuantity,
                    BuyAmountUSD = buyAmountUSD,
                    CoinQuantity = actualCoinQuantity
                };

                context.DbOrders.Add(dbOrder);
                await context.SaveChangesAsync();

                // Notify SignalR clients
                await _hubContext.Clients.Group($"orders_{config.Id}").SendAsync("OrderUpdated", new
                {
                    action = "BUY_NOW",
                    order = dbOrder,
                    timestamp = DateTime.UtcNow
                });

                _logger.LogInformation($"Buy Now executed: Order {dbOrder.Id} at {currentPrice} for {symbol}");

                return Ok(new
                {
                    success = true,
                    message = "Buy order executed successfully",
                    order = dbOrder,
                    binanceOrderId = buyOrder.Data.Id.ToString(),
                    price = currentPrice,
                    quantity = actualCoinQuantity,
                    sellTargetPrice = sellPrice
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in BuyNow");
                return StatusCode(500, new
                {
                    success = false,
                    message = ex.Message,
                    error = ex.ToString()
                });
            }
        }

        /// <summary>
        /// Sell Now - Execute a sell order immediately at market price for a specific order
        /// </summary>
        [HttpPost]
        public async Task<IActionResult> SellNow(req_SellNow req)
        {
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await context.Database.EnsureCreatedAsync();

                // Get order from database
                var dbOrder = await context.DbOrders.FindAsync(req.OrderId);
                if (dbOrder == null)
                {
                    return NotFound(new
                    {
                        success = false,
                        message = $"Order with ID {req.OrderId} not found"
                    });
                }

                // Validate order status
                if (dbOrder.Status != "WAITING_SELL" && dbOrder.Status != "BOUGHT")
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = $"Order is not in a sellable state. Current status: {dbOrder.Status}",
                        currentStatus = dbOrder.Status
                    });
                }

                // Get configuration
                var config = req.ConfigId.HasValue
                    ? await context.DbSettings.FindAsync(req.ConfigId.Value)
                    : await context.DbSettings.FindAsync(dbOrder.Setting_ID);

                if (config == null)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Configuration not found"
                    });
                }

                if (string.IsNullOrEmpty(config.API_KEY) || string.IsNullOrEmpty(config.API_SECRET))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "API credentials are missing in configuration"
                    });
                }

                var symbol = dbOrder.Symbol ?? config.SYMBOL;
                if (string.IsNullOrEmpty(symbol))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Symbol is required"
                    });
                }

                // Get coin quantity to sell
                var coinQuantityToSell = dbOrder.CoinQuantity ?? dbOrder.Quantity ?? 0;
                if (coinQuantityToSell <= 0)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = $"Invalid coin quantity for order {req.OrderId}. CoinQuantity: {dbOrder.CoinQuantity}, Quantity: {dbOrder.Quantity}"
                    });
                }

                // Create Binance REST client
                var restClient = new BinanceRestClient(options =>
                {
                    options.ApiCredentials = new ApiCredentials(config.API_KEY, config.API_SECRET);
                });

                // Get current price
                var ticker = await restClient.SpotApi.ExchangeData.GetPriceAsync(symbol);
                if (!ticker.Success)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = $"Failed to get current price for {symbol}: {ticker.Error?.Message}"
                    });
                }

                var currentPrice = ticker.Data.Price;

                // Place market sell order
                var sellOrder = await restClient.SpotApi.Trading.PlaceOrderAsync(
                    symbol: symbol,
                    side: OrderSide.Sell,
                    type: SpotOrderType.Market,
                    quantity: coinQuantityToSell);

                if (!sellOrder.Success)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = $"Sell order failed: {sellOrder.Error?.Message}",
                        error = sellOrder.Error?.ToString()
                    });
                }

                // Update order in database
                dbOrder.OrderSellID = sellOrder.Data.Id.ToString();
                dbOrder.PriceSellActual = currentPrice;
                dbOrder.DateSell = DateTime.UtcNow;
                dbOrder.Status = "SOLD";

                if (dbOrder.PriceBuy.HasValue)
                {
                    dbOrder.ProfitLoss = currentPrice - dbOrder.PriceBuy.Value;
                }

                await context.SaveChangesAsync();

                // Notify SignalR clients
                await _hubContext.Clients.Group($"orders_{config.Id}").SendAsync("OrderUpdated", new
                {
                    action = "SELL_NOW",
                    order = dbOrder,
                    timestamp = DateTime.UtcNow
                });

                _logger.LogInformation($"Sell Now executed: Order {dbOrder.Id} at {currentPrice} for {symbol}, Profit: {dbOrder.ProfitLoss}");

                return Ok(new
                {
                    success = true,
                    message = "Sell order executed successfully",
                    order = dbOrder,
                    binanceOrderId = sellOrder.Data.Id.ToString(),
                    price = currentPrice,
                    quantity = coinQuantityToSell,
                    profitLoss = dbOrder.ProfitLoss
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in SellNow");
                return StatusCode(500, new
                {
                    success = false,
                    message = ex.Message,
                    error = ex.ToString()
                });
            }
        }

        /// <summary>
        /// Manually reset the buy pause caused by insufficient USDT balance
        /// </summary>
        [HttpPost]
        public IActionResult ResetBuyPause()
        {
            try
            {
                _botWorkerService.ResetBuyPauseDueToInsufficientBalance();

                return Ok(new
                {
                    success = true,
                    message = "Buy pause (insufficient balance) reset successfully.",
                    isPaused = _botWorkerService.IsBuyPaused,
                    isPausedDueToInsufficientBalance = _botWorkerService.IsBuyPausedDueToInsufficientBalance,
                    isPausedDueToBorrowBanned = _botWorkerService.IsBuyPausedDueToBorrowBanned
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error resetting buy pause");
                return StatusCode(500, new
                {
                    success = false,
                    message = ex.Message
                });
            }
        }

        /// <summary>
        /// Manually reset the buy pause caused by Binance borrow ban (-3012)
        /// </summary>
        [HttpPost]
        public IActionResult ResetBorrowBanPause()
        {
            try
            {
                _botWorkerService.ResetBuyPauseDueToBorrowBanned();

                return Ok(new
                {
                    success = true,
                    message = "Buy pause (borrow banned) reset successfully. Bot can buy again.",
                    isPaused = _botWorkerService.IsBuyPaused,
                    isPausedDueToBorrowBanned = _botWorkerService.IsBuyPausedDueToBorrowBanned
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error resetting borrow-ban pause");
                return StatusCode(500, new
                {
                    success = false,
                    message = ex.Message
                });
            }
        }

        /// <summary>
        /// Set buy pause state (true = pause buying, false = resume — also clears borrow-ban pause)
        /// </summary>
        [HttpPost]
        public IActionResult SetBuyPauseState([FromBody] req_SetBuyPauseState req)
        {
            try
            {
                _botWorkerService.SetBuyPauseState(req.Pause);

                return Ok(new
                {
                    success = true,
                    message = req.Pause ? "Buy logic paused." : "Buy logic resumed.",
                    isPaused = _botWorkerService.IsBuyPaused,
                    isPausedDueToInsufficientBalance = _botWorkerService.IsBuyPausedDueToInsufficientBalance,
                    isPausedDueToBorrowBanned = _botWorkerService.IsBuyPausedDueToBorrowBanned,
                    isPauseLocked = _botWorkerService.IsBuyPauseLocked
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error setting buy pause state");
                return StatusCode(500, new
                {
                    success = false,
                    message = ex.Message
                });
            }
        }

        /// <summary>
        /// Lock buy-pause so a successful sell will NOT auto-resume buy (pause stays true).
        /// Lock=false returns to normal: sell can set pause=false again.
        /// Does not change pause itself — use with SetBuyPauseState.
        /// </summary>
        [HttpPost]
        public IActionResult SetBuyPauseLock([FromBody] req_SetBuyPauseLock req)
        {
            try
            {
                _botWorkerService.SetBuyPauseLock(req.Lock);

                return Ok(new
                {
                    success = true,
                    message = req.Lock
                        ? "Buy pause LOCKED: sell will not auto-resume buy."
                        : "Buy pause UNLOCKED: sell can auto-resume buy.",
                    isPaused = _botWorkerService.IsBuyPaused,
                    isPausedDueToInsufficientBalance = _botWorkerService.IsBuyPausedDueToInsufficientBalance,
                    isPauseLocked = _botWorkerService.IsBuyPauseLocked
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error setting buy pause lock");
                return StatusCode(500, new
                {
                    success = false,
                    message = ex.Message
                });
            }
        }

        /// <summary>
        /// Get current buy-pause status (insufficient balance and/or Binance borrow banned)
        /// </summary>
        [HttpPost]
        public IActionResult GetBuyPauseStatus()
        {
            try
            {
                var insufficient = _botWorkerService.IsBuyPausedDueToInsufficientBalance;
                var borrowBanned = _botWorkerService.IsBuyPausedDueToBorrowBanned;
                var pauseLocked = _botWorkerService.IsBuyPauseLocked;
                string message;
                if (borrowBanned && insufficient)
                    message = "Buy paused: insufficient balance AND Binance borrow banned (-3012).";
                else if (borrowBanned)
                    message = _botWorkerService.BorrowBanStatusMessage
                              ?? "Buy paused: Binance borrow banned (-3012). Checking allAssets every 2 minutes.";
                else if (insufficient && pauseLocked)
                    message = "Buy paused (locked): will stay paused even after sell until unlock + resume.";
                else if (insufficient)
                    message = "Buy logic is currently paused due to insufficient balance.";
                else
                    message = "Buy logic is active.";

                return Ok(new
                {
                    success = true,
                    isPaused = _botWorkerService.IsBuyPaused,
                    isPausedDueToInsufficientBalance = insufficient,
                    isPausedDueToBorrowBanned = borrowBanned,
                    isPauseLocked = pauseLocked,
                    borrowBanMessage = _botWorkerService.BorrowBanStatusMessage,
                    stopBuyBelowPrice = _botWorkerService.StopBuyBelowPrice,
                    message
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting buy pause status");
                return StatusCode(500, new
                {
                    success = false,
                    message = ex.Message
                });
            }
        }

        /// <summary>
        /// Set/clear price zone that blocks Buy when market price is below the value.
        /// Body: { "price": 1.85 } or { "price": null } to clear.
        /// </summary>
        [HttpPost]
        public IActionResult SetStopBuyBelowPrice([FromBody] req_SetStopBuyBelowPrice req)
        {
            try
            {
                _botWorkerService.SetStopBuyBelowPrice(req?.Price);
                var price = _botWorkerService.StopBuyBelowPrice;
                return Ok(new
                {
                    success = true,
                    stopBuyBelowPrice = price,
                    enabled = price.HasValue,
                    message = price.HasValue
                        ? $"Stop-buy-below set to {price.Value}. No Buy when price < {price.Value}."
                        : "Stop-buy-below cleared. Buy zone restriction disabled."
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error setting stop-buy-below price");
                return StatusCode(500, new
                {
                    success = false,
                    message = ex.Message
                });
            }
        }

        /// <summary>Get current stop-buy-below price zone.</summary>
        [HttpPost]
        public IActionResult GetStopBuyBelowPrice()
        {
            try
            {
                var price = _botWorkerService.StopBuyBelowPrice;
                return Ok(new
                {
                    success = true,
                    stopBuyBelowPrice = price,
                    enabled = price.HasValue,
                    message = price.HasValue
                        ? $"Buy blocked when price < {price.Value}."
                        : "Stop-buy-below is not set."
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting stop-buy-below price");
                return StatusCode(500, new
                {
                    success = false,
                    message = ex.Message
                });
            }
        }

        /// <summary>
        /// Get the current next buy price threshold calculated by ProcessPriceUpdateAsync
        /// </summary>
        [HttpPost]
        public IActionResult GetNextBuyPrice()
        {
            try
            {
                var buyThreshold = _botWorkerService.CurrentBuyThreshold;

                return Ok(new
                {
                    success = true,
                    nextBuyPrice = buyThreshold,
                    hasThreshold = buyThreshold.HasValue,
                    message = buyThreshold.HasValue
                        ? $"Next buy price threshold: {buyThreshold.Value}"
                        : "No buy threshold calculated yet. Bot may buy immediately if no orders exist."
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting next buy price");
                return StatusCode(500, new
                {
                    success = false,
                    message = ex.Message
                });
            }
        }

        /// <summary>
        /// Get the current sold price (_isSold_Price) updated in real-time
        /// </summary>
        [HttpPost]
        public IActionResult GetSoldPrice()
        {
            try
            {
                var soldPrice = _botWorkerService.Pa_isSold_Price;

                return Ok(new
                {
                    success = true,
                    soldPrice = soldPrice,
                    hasSoldPrice = soldPrice.HasValue,
                    message = soldPrice.HasValue
                        ? $"Current sold price: {soldPrice.Value}"
                        : "No sold price available yet. This value is updated in real-time when orders are sold."
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting sold price");
                return StatusCode(500, new
                {
                    success = false,
                    message = ex.Message
                });
            }
        }

        /// <summary>Ensure UseMarginCross column exists (for existing DBs without migrations).</summary>
        private static async Task EnsureMarginCrossColumnAsync(ApplicationDbContext context)
        {
            try
            {
                await context.Database.EnsureCreatedAsync();

                var connection = context.Database.GetDbConnection();
                if (connection.State != System.Data.ConnectionState.Open)
                    await connection.OpenAsync();

                try
                {
                    // Check if column already exists to avoid SQLite "duplicate column" error + EF error log spam
                    using var checkCmd = connection.CreateCommand();
                    checkCmd.CommandText = "PRAGMA table_info('db_setting');";

                    var exists = false;
                    using (var reader = await checkCmd.ExecuteReaderAsync())
                    {
                        while (await reader.ReadAsync())
                        {
                            // PRAGMA table_info columns: cid, name, type, notnull, dflt_value, pk
                            var name = reader["name"]?.ToString();
                            if (string.Equals(name, "UseMarginCross", StringComparison.OrdinalIgnoreCase))
                            {
                                exists = true;
                                break;
                            }
                        }
                    }

                    if (!exists)
                    {
                        await context.Database.ExecuteSqlRawAsync(
                            "ALTER TABLE db_setting ADD COLUMN UseMarginCross INTEGER DEFAULT 0");
                    }
                }
                finally
                {
                    if (connection.State == System.Data.ConnectionState.Open)
                        await connection.CloseAsync();
                }
            }
            catch
            {
                // Column already exists or other schema error - ignore
            }
        }
    }

    public class req_SetBuyPauseState
    {
        public bool Pause { get; set; }
    }

    public class req_SetBuyPauseLock
    {
        public bool Lock { get; set; }
    }

    public class req_SetStopBuyBelowPrice
    {
        /// <summary>Price floor for Buy. null or &lt;= 0 clears the zone.</summary>
        public decimal? Price { get; set; }
    }
}
