using FinanceCore.Api.Http;
using FinanceCore.Core.Chains;
using FinanceCore.Core.Masters;
using FinanceCore.Core.Periods;
using FinanceCore.Core.Retention;
using FinanceCore.Core.Roles;
using FinanceCore.Data;

namespace FinanceCore.Api.Commands;

/// <summary>The payload of the commands that name only a company.</summary>
public sealed record CompanyRequest(Guid CompanyId);

/// <summary>
/// The master data and configuration commands (07, 11.1, 06, 7): partners, payment terms, account roles, retention rules, fiscal years, period status
/// and the readiness and activation of a company. The permission of each is checked by the command. Creating a tenant or a company is not here: it is
/// the platform CLI's (F-IMPL-30).
/// </summary>
public sealed class ConfigModule : ICommandModule
{
    public void Register(CommandCatalog catalog)
    {
        catalog.Add<CreatePartnerRequest, MasterResult>("business-partners:create", MasterRules.PartnerPermission, (sp, t, c, r, ct) => sp.GetRequiredService<PartnerCommands>().CreateAsync(t, c, r, ct));
        catalog.Add<UpdatePartnerRequest, MasterResult>("business-partners:update", MasterRules.PartnerPermission, (sp, t, c, r, ct) => sp.GetRequiredService<PartnerCommands>().UpdateAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("business-partners:deactivate", MasterRules.PartnerPermission, (sp, t, c, r, ct) => sp.GetRequiredService<PartnerCommands>().DeactivateAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("business-partners:reactivate", MasterRules.PartnerPermission, (sp, t, c, r, ct) => sp.GetRequiredService<PartnerCommands>().ReactivateAsync(t, c, r, ct));

        catalog.Add<CreateGlAccountRequest, MasterResult>("gl-accounts:create", GlAccountCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<GlAccountCommands>().CreateAsync(t, c, r, ct));
        catalog.Add<UpdateGlAccountRequest, MasterResult>("gl-accounts:update", GlAccountCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<GlAccountCommands>().UpdateAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("gl-accounts:deactivate", GlAccountCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<GlAccountCommands>().DeactivateAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("gl-accounts:reactivate", GlAccountCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<GlAccountCommands>().ReactivateAsync(t, c, r, ct));

        catalog.Add<CreateCompanyGroupRequest, MasterResult>("company-groups:create", OrganisationCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<OrganisationCommands>().CreateGroupAsync(t, c, r, ct));
        catalog.Add<UpdateCompanyGroupRequest, MasterResult>("company-groups:update", OrganisationCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<OrganisationCommands>().UpdateGroupAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("company-groups:deactivate", OrganisationCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<OrganisationCommands>().DeactivateGroupAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("company-groups:reactivate", OrganisationCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<OrganisationCommands>().ReactivateGroupAsync(t, c, r, ct));
        catalog.Add<CopyCompanySetupRequest, CopySetupResult>(CompanySetupCopier.CommandName, CompanySetupCopier.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<CompanySetupCopier>().CopyAsync(t, c, r, ct));
        catalog.Add<CreateCompanyRequest, MasterResult>("companies:create", OrganisationCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<OrganisationCommands>().CreateCompanyAsync(t, c, r, ct));
        catalog.Add<AssignCompanyGroupRequest, MasterResult>("group-memberships:assign", OrganisationCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<OrganisationCommands>().AssignGroupAsync(t, c, r, ct));
        catalog.Add<UpdateCompanyRequest, MasterResult>("companies:update", OrganisationCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<OrganisationCommands>().UpdateCompanyAsync(t, c, r, ct));

        catalog.Add<CreatePaymentTermsRequest, MasterResult>("payment-terms:create", MasterRules.ConfigPermission, (sp, t, c, r, ct) => sp.GetRequiredService<PaymentTermsCommands>().CreateAsync(t, c, r, ct));
        catalog.Add<UpdatePaymentTermsRequest, MasterResult>("payment-terms:update", MasterRules.ConfigPermission, (sp, t, c, r, ct) => sp.GetRequiredService<PaymentTermsCommands>().UpdateAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("payment-terms:deactivate", MasterRules.ConfigPermission, (sp, t, c, r, ct) => sp.GetRequiredService<PaymentTermsCommands>().DeactivateAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("payment-terms:reactivate", MasterRules.ConfigPermission, (sp, t, c, r, ct) => sp.GetRequiredService<PaymentTermsCommands>().ReactivateAsync(t, c, r, ct));

        catalog.Add<CreateDimensionTypeRequest, MasterResult>("dimension-types:create", MasterRules.DimensionPermission, (sp, t, c, r, ct) => sp.GetRequiredService<DimensionCommands>().CreateTypeAsync(t, c, r, ct));
        catalog.Add<UpdateDimensionTypeRequest, MasterResult>("dimension-types:update", MasterRules.DimensionPermission, (sp, t, c, r, ct) => sp.GetRequiredService<DimensionCommands>().UpdateTypeAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("dimension-types:deactivate", MasterRules.DimensionPermission, (sp, t, c, r, ct) => sp.GetRequiredService<DimensionCommands>().DeactivateTypeAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("dimension-types:reactivate", MasterRules.DimensionPermission, (sp, t, c, r, ct) => sp.GetRequiredService<DimensionCommands>().ReactivateTypeAsync(t, c, r, ct));
        catalog.Add<CreateDimensionValueRequest, MasterResult>("dimension-values:create", MasterRules.DimensionPermission, (sp, t, c, r, ct) => sp.GetRequiredService<DimensionCommands>().CreateValueAsync(t, c, r, ct));
        catalog.Add<UpdateDimensionValueRequest, MasterResult>("dimension-values:update", MasterRules.DimensionPermission, (sp, t, c, r, ct) => sp.GetRequiredService<DimensionCommands>().UpdateValueAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("dimension-values:deactivate", MasterRules.DimensionPermission, (sp, t, c, r, ct) => sp.GetRequiredService<DimensionCommands>().DeactivateValueAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("dimension-values:reactivate", MasterRules.DimensionPermission, (sp, t, c, r, ct) => sp.GetRequiredService<DimensionCommands>().ReactivateValueAsync(t, c, r, ct));
        catalog.Add<CreateAccountDimensionRuleRequest, MasterResult>("account-dimension-rules:create", DimensionCommands.RulePermission, (sp, t, c, r, ct) => sp.GetRequiredService<DimensionCommands>().CreateRuleAsync(t, c, r, ct));
        catalog.Add<UpdateAccountDimensionRuleRequest, MasterResult>("account-dimension-rules:update", DimensionCommands.RulePermission, (sp, t, c, r, ct) => sp.GetRequiredService<DimensionCommands>().UpdateRuleAsync(t, c, r, ct));

        catalog.Add<CreateTaxClassRequest, MasterResult>("tax-classes:create", TaxCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxCommands>().CreateClassAsync(t, c, r, ct));
        catalog.Add<UpdateTaxClassRequest, MasterResult>("tax-classes:update", TaxCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxCommands>().UpdateClassAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("tax-classes:deactivate", TaxCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxCommands>().DeactivateClassAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("tax-classes:reactivate", TaxCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxCommands>().ReactivateClassAsync(t, c, r, ct));
        catalog.Add<CreateVatRegistrationRequest, MasterResult>("company-vat-registrations:create", TaxCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxCommands>().CreateRegistrationAsync(t, c, r, ct));
        catalog.Add<UpdateVatRegistrationRequest, MasterResult>("company-vat-registrations:update", TaxCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxCommands>().UpdateRegistrationAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("company-vat-registrations:deactivate", TaxCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxCommands>().DeactivateRegistrationAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("company-vat-registrations:reactivate", TaxCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxCommands>().ReactivateRegistrationAsync(t, c, r, ct));
        catalog.Add<CreateTaxCodeRequest, MasterResult>("tax-codes:create", TaxCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxCommands>().CreateCodeAsync(t, c, r, ct));
        catalog.Add<UpdateTaxCodeRequest, MasterResult>("tax-codes:update", TaxCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxCommands>().UpdateCodeAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("tax-codes:deactivate", TaxCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxCommands>().DeactivateCodeAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("tax-codes:reactivate", TaxCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxCommands>().ReactivateCodeAsync(t, c, r, ct));
        catalog.Add<CreateTaxCodeVersionRequest, TaxCodeVersionResult>("tax-codes:create-version", TaxCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxCommands>().CreateVersionAsync(t, c, r, ct));
        catalog.Add<CreateTaxReturnBoxRequest, MasterResult>("tax-return-boxes:create", TaxCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxCommands>().CreateBoxAsync(t, c, r, ct));
        catalog.Add<UpdateTaxReturnBoxRequest, MasterResult>("tax-return-boxes:update", TaxCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxCommands>().UpdateBoxAsync(t, c, r, ct));
        catalog.Add<TaxReturnBoxStatusRequest, MasterResult>("tax-return-boxes:deactivate", TaxCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxCommands>().DeactivateBoxAsync(t, c, r, ct));
        catalog.Add<TaxReturnBoxStatusRequest, MasterResult>("tax-return-boxes:reactivate", TaxCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxCommands>().ReactivateBoxAsync(t, c, r, ct));

        catalog.Add<CreatePartnerTaxRegistrationRequest, MasterResult>("partner-tax-registrations:create", TaxDeterminationCommands.RegistrationPermission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxDeterminationCommands>().CreateRegistrationAsync(t, c, r, ct));
        catalog.Add<UpdatePartnerTaxRegistrationRequest, MasterResult>("partner-tax-registrations:update", TaxDeterminationCommands.RegistrationPermission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxDeterminationCommands>().UpdateRegistrationAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("partner-tax-registrations:deactivate", TaxDeterminationCommands.RegistrationPermission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxDeterminationCommands>().DeactivateRegistrationAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("partner-tax-registrations:reactivate", TaxDeterminationCommands.RegistrationPermission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxDeterminationCommands>().ReactivateRegistrationAsync(t, c, r, ct));
        catalog.Add<CreateTaxRuleRequest, TaxRuleResult>("tax-determination-rules:create", TaxDeterminationCommands.RulePermission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxDeterminationCommands>().CreateRuleAsync(t, c, r, ct));
        catalog.Add<CreateTaxRuleVersionRequest, TaxRuleResult>("tax-determination-rules:create-version", TaxDeterminationCommands.RulePermission, (sp, t, c, r, ct) => sp.GetRequiredService<TaxDeterminationCommands>().CreateRuleVersionAsync(t, c, r, ct));

        catalog.Add<CreateDeductionKeyRequest, MasterResult>("vat-deduction-keys:create", DeductionCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<DeductionCommands>().CreateKeyAsync(t, c, r, ct));
        catalog.Add<UpdateDeductionKeyRequest, MasterResult>("vat-deduction-keys:update", DeductionCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<DeductionCommands>().UpdateKeyAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("vat-deduction-keys:deactivate", DeductionCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<DeductionCommands>().DeactivateKeyAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>("vat-deduction-keys:reactivate", DeductionCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<DeductionCommands>().ReactivateKeyAsync(t, c, r, ct));
        catalog.Add<CreateDeductionRateRequest, DeductionRateResult>("vat-deduction-rates:create-version", DeductionCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<DeductionCommands>().CreateRateAsync(t, c, r, ct));

        catalog.Add<AssignAccountRoleRequest, AssignedAccountRole>("account-role-assignments:create", AccountRoleAssigner.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<AccountRoleAssigner>().AssignAsync(t, c, r, ct));
        catalog.Add<CreateRetentionRuleVersionRequest, CreatedRetentionRule>("retention-rules:create-version", RetentionRules.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<RetentionRuleCommands>().CreateVersionAsync(t, c, r, ct));

        catalog.Add<AnonymisationRunRequest, AnonymisationRunResult>(Anonymisation.RunCommand, Anonymisation.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<AnonymisationCommands>().RunAsync(t, c, r, ct));
        catalog.Add<CreateDataSubjectRequest, DataSubjectRequestResult>(DataSubjectRequests.CreateCommand, DataSubjectRequests.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<DataSubjectCommands>().CreateAsync(t, c, r, ct));
        catalog.Add<UpdateDataSubjectStatusRequest, DataSubjectRequestResult>(DataSubjectRequests.UpdateStatusCommand, DataSubjectRequests.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<DataSubjectCommands>().UpdateStatusAsync(t, c, r, ct));
        catalog.Add<DecideDataSubjectRequest, DataSubjectRequestResult>(DataSubjectRequests.DecideCommand, DataSubjectRequests.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<DataSubjectCommands>().DecideAsync(t, c, r, ct));
        catalog.Add<CompleteDataSubjectRequest, DataSubjectRequestResult>(DataSubjectRequests.CompleteCommand, DataSubjectRequests.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<DataSubjectCommands>().CompleteAsync(t, c, r, ct));
        catalog.Add<WithdrawDataSubjectRequest, DataSubjectRequestResult>(DataSubjectRequests.WithdrawCommand, DataSubjectRequests.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<DataSubjectCommands>().WithdrawAsync(t, c, r, ct));
        catalog.Add<PlaceLegalHoldRequest, LegalHoldResult>(LegalHolds.PlaceCommand, LegalHolds.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<LegalHoldCommands>().PlaceAsync(t, c, r, ct));
        catalog.Add<AddLegalHoldDocumentsRequest, LegalHoldResult>(LegalHolds.AddDocumentsCommand, LegalHolds.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<LegalHoldCommands>().AddDocumentsAsync(t, c, r, ct));
        catalog.Add<ReleaseLegalHoldRequest, LegalHoldResult>(LegalHolds.ReleaseCommand, LegalHolds.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<LegalHoldCommands>().ReleaseAsync(t, c, r, ct));

        catalog.Add<OpenFiscalYearRequest, OpenedFiscalYear>("fiscal-years:open", FiscalYearOpener.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<FiscalYearOpener>().OpenAsync(t, c, r, ct));
        catalog.Add<PeriodRef, PeriodStatusChange>("periods:soft-close", PeriodStatusCommands.SoftClosePermission, (sp, t, c, r, ct) => sp.GetRequiredService<PeriodStatusCommands>().SoftCloseAsync(t, c, r, ct));
        catalog.Add<PeriodRef, PeriodStatusChange>("periods:hard-close", PeriodStatusCommands.HardClosePermission, (sp, t, c, r, ct) => sp.GetRequiredService<PeriodStatusCommands>().HardCloseAsync(t, c, r, ct));
        catalog.Add<ReopenPeriodRequest, PeriodStatusChange>("periods:reopen", PeriodStatusCommands.ReopenPermission, (sp, t, c, r, ct) => sp.GetRequiredService<PeriodStatusCommands>().ReopenAsync(t, c, r, ct));

        catalog.Add<VerifyChainRequest, ChainVerificationResult>("chains:verify", ChainVerification.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<ChainVerification>().VerifyAsync(t, c, r, ct));
        catalog.Add<CompanyRequest, ReadinessReport>("companies:check-readiness", CompanyActivator.ReadPermission, (sp, t, c, r, ct) => sp.GetRequiredService<CompanyActivator>().CheckReadinessAsync(t, c, r.CompanyId, ct));
        catalog.Add<CreateConsolidationSettingVersionRequest, ConsolidationSettingVersionResult>("company-consolidation-settings:create-version", ConsolidationSettingCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<ConsolidationSettingCommands>().CreateVersionAsync(t, c, r, ct));
        catalog.Add<CreateInventoryMasterRequest, MasterResult>(GroupChartCommands.Resource + ":create", GroupChartCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<GroupChartCommands>().CreateAsync(t, c, r, ct));
        catalog.Add<UpdateInventoryMasterRequest, MasterResult>(GroupChartCommands.Resource + ":update", GroupChartCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<GroupChartCommands>().UpdateAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>(GroupChartCommands.Resource + ":deactivate", GroupChartCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<GroupChartCommands>().DeactivateAsync(t, c, r, ct));
        catalog.Add<MasterStatusRequest, MasterResult>(GroupChartCommands.Resource + ":reactivate", GroupChartCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<GroupChartCommands>().ReactivateAsync(t, c, r, ct));
        catalog.Add<GetMasterRequest, MasterRowResult>(GroupChartCommands.Resource + ":get", MasterReads.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<MasterReads>().GetAsync(t, c, GroupChartCommands.ReadSpec, r, ct));
        catalog.Add<ListMasterRequest, MasterRowList>(GroupChartCommands.Resource + ":list", MasterReads.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<MasterReads>().ListAsync(t, c, GroupChartCommands.ReadSpec, r, ct));
        catalog.Add<CreateAccountGroupMappingRequest, AccountGroupMappingResult>(AccountGroupMappingCommands.Resource + ":create", AccountGroupMappingCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<AccountGroupMappingCommands>().CreateAsync(t, c, r, ct));
        catalog.Add<ListMasterRequest, MasterRowList>(AccountGroupMappingCommands.Resource + ":list", MasterReads.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<MasterReads>().ListAsync(t, c, AccountGroupMappingCommands.ReadSpec, r, ct));
        catalog.Add<ListMasterRequest, MasterRowList>("company-consolidation-settings:list", MasterReads.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<MasterReads>().ListAsync(t, c, ConsolidationSettingCommands.ReadSpec, r, ct));
        catalog.Add<MarkRatesUsedRequest, MarkedRatesResult>("exchange-rates:mark-used", RateUsageCommands.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<RateUsageCommands>().MarkUsedAsync(t, c, r, ct));
        catalog.Add<CompanyRequest, ActivatedCompany>("companies:activate", CompanyActivator.ActivatePermission, (sp, t, c, r, ct) => sp.GetRequiredService<CompanyActivator>().ActivateAsync(t, c, r.CompanyId, ct));

        // the set-up of a tenant (09, 3): the ids a caller needs to post, read as lists and, where the key is one id, by key
        foreach (MasterReadSpec spec in MasterReads.SetupSpecs)
        {
            MasterReadSpec s = spec;
            catalog.Add<ListMasterRequest, MasterRowList>(s.Resource + ":list", MasterReads.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<MasterReads>().ListAsync(t, c, s, r, ct));
            if (!s.NoGet) catalog.Add<GetMasterRequest, MasterRowResult>(s.Resource + ":get", MasterReads.Permission, (sp, t, c, r, ct) => sp.GetRequiredService<MasterReads>().GetAsync(t, c, s, r, ct));
        }
    }
}
