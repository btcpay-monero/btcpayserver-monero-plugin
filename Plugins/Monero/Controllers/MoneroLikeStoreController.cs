using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading.Tasks;

using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Monero.Configuration;
using BTCPayServer.Plugins.Monero.Payments;
using BTCPayServer.Plugins.Monero.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Monero.Controllers;

[Route("stores/{storeId}/monerolike")]
[Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[Authorize(Policy = Policies.CanModifyStoreSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[Authorize(Policy = Policies.CanModifyServerSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
public class MoneroLikeStoreController : Controller
{
    private const string ViewPath = "/Views/Monero/GetStoreMoneroLikePaymentMethod.cshtml";

    private readonly MoneroLikeConfiguration _MoneroLikeConfiguration;
    private readonly StoreRepository _StoreRepository;
    private readonly IMoneroStoreBackend _backend;
    private readonly PaymentMethodHandlerDictionary _handlers;
    private readonly ILogger<MoneroLikeStoreController> _logger;
    private readonly IMoneroSummaryProvider _summaries;
    private IStringLocalizer StringLocalizer { get; }

    public MoneroLikeStoreController(MoneroLikeConfiguration moneroLikeConfiguration,
        StoreRepository storeRepository,
        IMoneroStoreBackend backend,
        PaymentMethodHandlerDictionary handlers,
        IStringLocalizer stringLocalizer,
        ILogger<MoneroLikeStoreController> logger,
        IMoneroSummaryProvider summaries)
    {
        _MoneroLikeConfiguration = moneroLikeConfiguration;
        _StoreRepository = storeRepository;
        _backend = backend;
        _handlers = handlers;
        StringLocalizer = stringLocalizer;
        _logger = logger;
        _summaries = summaries;
    }

    private StoreData StoreData => HttpContext.GetStoreData();

    [NonAction]
    public async Task<MoneroLikePaymentMethodListViewModel> GetPaymentMethodsAsync(StoreData storeData)
    {
        var excludeFilters = storeData.GetStoreBlob().GetExcludedPaymentMethods();

        var accountsList = _MoneroLikeConfiguration.MoneroLikeConfigurationItems.ToDictionary(pair => pair.Key,
            pair => GetAccounts(pair.Key));

        await Task.WhenAll(accountsList.Values);
        return new MoneroLikePaymentMethodListViewModel
        {
            Items = _MoneroLikeConfiguration.MoneroLikeConfigurationItems.Select(pair =>
                GetMoneroPaymentMethodViewModel(storeData, pair.Key, excludeFilters,
                    accountsList[pair.Key].Result))
        };
    }

    private async Task<IReadOnlyList<MoneroAccountInfo>> GetAccounts(string cryptoCode)
    {
        try
        {
            return await _backend.GetAccounts(cryptoCode);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get accounts for {CryptoCode}", SanitizeForLog(cryptoCode));
            return null;
        }
    }

    private static string SanitizeForLog(string value) =>
        value?.Replace("\r", string.Empty).Replace("\n", string.Empty) ?? string.Empty;

    private MoneroLikePaymentMethodViewModel GetMoneroPaymentMethodViewModel(
        StoreData storeData, string cryptoCode,
        IPaymentFilter excludeFilters, IReadOnlyList<MoneroAccountInfo> accountList)
    {
        var monero = storeData.GetPaymentMethodConfigs(_handlers)
            .Where(s => s.Value is MoneroPaymentPromptDetails)
            .Select(s => (PaymentMethodId: s.Key, Details: (MoneroPaymentPromptDetails)s.Value));
        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId(cryptoCode);
        var settings = monero.Where(method => method.PaymentMethodId == pmi).Select(m => m.Details).SingleOrDefault();

        var accounts = accountList?.Select(account =>
            new SelectListItem(
                $"{account.Index} - {(string.IsNullOrEmpty(account.Label) ? "No label" : account.Label)}",
                account.Index.ToString()));

        var settlementThresholdChoice = MoneroLikeSettlementThresholdChoice.StoreSpeedPolicy;
        if (settings != null && settings.InvoiceSettledConfirmationThreshold is { } confirmations)
        {
            settlementThresholdChoice = confirmations switch
            {
                0 => MoneroLikeSettlementThresholdChoice.ZeroConfirmation,
                1 => MoneroLikeSettlementThresholdChoice.AtLeastOne,
                10 => MoneroLikeSettlementThresholdChoice.AtLeastTen,
                _ => MoneroLikeSettlementThresholdChoice.Custom
            };
        }
        _summaries.Summaries.TryGetValue(cryptoCode, out var summary);

        return new MoneroLikePaymentMethodViewModel
        {
            Enabled =
                settings != null &&
                !excludeFilters.Match(PaymentTypes.CHAIN.GetPaymentMethodId(cryptoCode)),
            Summary = summary,
            CryptoCode = cryptoCode,
            AccountIndex = settings?.AccountIndex ?? accountList?.FirstOrDefault()?.Index ?? 0,
            Accounts = accounts == null
                ? null
                : new SelectList(accounts, nameof(SelectListItem.Value),
                    nameof(SelectListItem.Text)),
            SupportsAccountCreation = _backend.SupportsAccountCreation,
            SupportsWalletCreation = _backend.GetWalletCreationBlocker(cryptoCode) is null,
            SettlementConfirmationThresholdChoice = settlementThresholdChoice,
            CustomSettlementConfirmationThreshold =
                settings != null &&
                settlementThresholdChoice is MoneroLikeSettlementThresholdChoice.Custom
                    ? settings.InvoiceSettledConfirmationThreshold
                    : null
        };
    }

    private async Task<MoneroLikePaymentMethodViewModel> RebuildViewModel(
        MoneroLikePaymentMethodViewModel posted, string cryptoCode)
    {
        var paymentMethodViewModel = GetMoneroPaymentMethodViewModel(StoreData, cryptoCode,
            StoreData.GetStoreBlob().GetExcludedPaymentMethods(), await GetAccounts(cryptoCode));

        paymentMethodViewModel.Enabled = posted.Enabled;
        paymentMethodViewModel.NewAccountLabel = posted.NewAccountLabel;
        paymentMethodViewModel.AccountIndex = posted.AccountIndex;
        paymentMethodViewModel.PrimaryAddress = posted.PrimaryAddress;
        paymentMethodViewModel.RestoreHeight = posted.RestoreHeight;
        paymentMethodViewModel.SettlementConfirmationThresholdChoice = posted.SettlementConfirmationThresholdChoice;
        paymentMethodViewModel.CustomSettlementConfirmationThreshold = posted.CustomSettlementConfirmationThreshold;
        return paymentMethodViewModel;
    }

    [HttpGet("{cryptoCode}")]
    public async Task<IActionResult> GetStoreMoneroLikePaymentMethod(string cryptoCode)
    {
        cryptoCode = cryptoCode.ToUpperInvariant();
        if (!_MoneroLikeConfiguration.MoneroLikeConfigurationItems.ContainsKey(cryptoCode))
        {
            return NotFound();
        }

        var vm = GetMoneroPaymentMethodViewModel(StoreData, cryptoCode,
            StoreData.GetStoreBlob().GetExcludedPaymentMethods(), await GetAccounts(cryptoCode));
        return View(ViewPath, vm);
    }

    [HttpPost("{cryptoCode}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> GetStoreMoneroLikePaymentMethod(MoneroLikePaymentMethodViewModel viewModel,
        string command, string cryptoCode)
    {
        cryptoCode = cryptoCode.ToUpperInvariant();
        if (!_MoneroLikeConfiguration.MoneroLikeConfigurationItems.ContainsKey(cryptoCode))
        {
            return NotFound();
        }

        if (command == "add-account")
        {
            if (!_backend.SupportsAccountCreation)
            {
                return BadRequest();
            }

            try
            {
                viewModel.AccountIndex = await _backend.CreateAccount(cryptoCode, viewModel.NewAccountLabel);
            }
            catch (Exception)
            {
                ModelState.AddModelError(nameof(viewModel.AccountIndex),
                    StringLocalizer["Could not create a new account."]);
            }
        }
        else if (command == "set-wallet-details")
        {
            var valid = true;
            if (viewModel.PrimaryAddress == null)
            {
                ModelState.AddModelError(nameof(viewModel.PrimaryAddress),
                    StringLocalizer["Please set your primary public address"]);
                valid = false;
            }

            if (viewModel.PrivateViewKey == null)
            {
                ModelState.AddModelError(nameof(viewModel.PrivateViewKey),
                    StringLocalizer["Please set your private view key"]);
                valid = false;
            }

            var blocker = _backend.GetWalletCreationBlocker(cryptoCode);
            if (blocker != null)
            {
                ModelState.AddModelError(nameof(viewModel.PrimaryAddress), blocker);
                valid = false;
            }

            if (valid)
            {
                if (_summaries.Summaries.TryGetValue(cryptoCode, out var summary) && summary.WalletAvailable)
                {
                    TempData.SetStatusMessageModel(new StatusMessageModel
                    {
                        Severity = StatusMessageModel.StatusSeverity.Error,
                        Message = StringLocalizer[
                            "There is already an active wallet configured for {0}. Replacing it would break any existing invoices!",
                            cryptoCode].Value
                    });
                    return RedirectToAction(nameof(GetStoreMoneroLikePaymentMethod), new { cryptoCode });
                }
                try
                {
                    await _backend.SetupWallet(cryptoCode, viewModel.PrimaryAddress,
                        viewModel.PrivateViewKey, viewModel.RestoreHeight);
                }
                catch (Exception ex)
                {
                    ModelState.AddModelError(nameof(viewModel.AccountIndex),
                        StringLocalizer["Could not generate view wallet from keys: {0}", ex.Message]);
                    return View(ViewPath, await RebuildViewModel(viewModel, cryptoCode));
                }

                TempData.SetStatusMessageModel(new StatusMessageModel
                {
                    Severity = StatusMessageModel.StatusSeverity.Info,
                    Message = StringLocalizer["View-only wallet created. The wallet will soon become available."]
                        .Value
                });
                return RedirectToAction(nameof(GetStoreMoneroLikePaymentMethod), new { cryptoCode });
            }
        }

        if (!ModelState.IsValid)
        {
            return View(ViewPath, await RebuildViewModel(viewModel, cryptoCode));
        }

        var storeData = StoreData;
        var blob = storeData.GetStoreBlob();
        storeData.SetPaymentMethodConfig(_handlers[PaymentTypes.CHAIN.GetPaymentMethodId(cryptoCode)],
            new MoneroPaymentPromptDetails
            {
                AccountIndex = viewModel.AccountIndex,
                InvoiceSettledConfirmationThreshold = viewModel.SettlementConfirmationThresholdChoice switch
                {
                    MoneroLikeSettlementThresholdChoice.ZeroConfirmation => 0,
                    MoneroLikeSettlementThresholdChoice.AtLeastOne => 1,
                    MoneroLikeSettlementThresholdChoice.AtLeastTen => 10,
                    MoneroLikeSettlementThresholdChoice.Custom when viewModel.CustomSettlementConfirmationThreshold is
                        { } custom => custom,
                    _ => null
                }
            });

        blob.SetExcluded(PaymentTypes.CHAIN.GetPaymentMethodId(viewModel.CryptoCode), !viewModel.Enabled);
        storeData.SetStoreBlob(blob);
        await _StoreRepository.UpdateStore(storeData);
        return RedirectToAction("GetStoreMoneroLikePaymentMethod", new { cryptoCode });
    }

    public class MoneroLikePaymentMethodListViewModel
    {
        public IEnumerable<MoneroLikePaymentMethodViewModel> Items { get; set; }
    }

    public class MoneroLikePaymentMethodViewModel : IValidatableObject
    {
        public MoneroSummary Summary { get; set; }
        public string CryptoCode { get; set; }
        public string NewAccountLabel { get; set; }
        public long AccountIndex { get; set; }
        public bool Enabled { get; set; }

        public IEnumerable<SelectListItem> Accounts { get; set; }
        public bool SupportsAccountCreation { get; set; }
        public bool SupportsWalletCreation { get; set; }
        public bool WalletFileFound { get; set; }
        [Display(Name = "Primary Public Address")]
        public string PrimaryAddress { get; set; }
        [Display(Name = "Private View Key")]
        public string PrivateViewKey { get; set; }
        [Display(Name = "Restore Height")]
        public uint RestoreHeight { get; set; }
        [Display(Name = "Consider the invoice settled when the payment transaction …")]
        public MoneroLikeSettlementThresholdChoice SettlementConfirmationThresholdChoice { get; set; }
        [Display(Name = "Required Confirmations"), Range(0, 100)]
        public int? CustomSettlementConfirmationThreshold { get; set; }

        public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
        {
            if (SettlementConfirmationThresholdChoice is MoneroLikeSettlementThresholdChoice.Custom
                && CustomSettlementConfirmationThreshold is null)
            {
                yield return new ValidationResult(
                    "You must specify the number of required confirmations when using a custom threshold.",
                    new[] { nameof(CustomSettlementConfirmationThreshold) });
            }
        }
    }

    public enum MoneroLikeSettlementThresholdChoice
    {
        [Display(Name = "Store Speed Policy", Description = "Use the store's speed policy")]
        StoreSpeedPolicy,
        [Display(Name = "Zero Confirmation", Description = "Is unconfirmed")]
        ZeroConfirmation,
        [Display(Name = "At Least One", Description = "Has at least 1 confirmation")]
        AtLeastOne,
        [Display(Name = "At Least Ten", Description = "Has at least 10 confirmations")]
        AtLeastTen,
        [Display(Name = "Custom", Description = "Custom")]
        Custom
    }
}