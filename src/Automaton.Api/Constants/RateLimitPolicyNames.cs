namespace Automaton.Api.Constants;

public static class RateLimitPolicyNames
{
    public const string AuthLogin = "AuthLogin";
    public const string AuthRegistration = "AuthRegistration";
    public const string AuthForgotPassword = "AuthForgotPassword";
    public const string AuthResendConfirmation = "AuthResendConfirmation";
    public const string AuthResetPassword = "AuthResetPassword";
    public const string AuthTwoFactor = "AuthTwoFactor";
    public const string AuthCompanySignIn = "AuthCompanySignIn";
    public const string AuthStateRead = "AuthStateRead";
    public const string AuthRefreshToken = "AuthRefreshToken";
    public const string ApiKeyValidation = "ApiKeyValidation";
    public const string InvitationAccept = "InvitationAccept";
    public const string CliApproval = "CliApproval";
    public const string PublicAppControllerExecution = "PublicAppControllerExecution";
    public const string PublicAppFlowExecution = "PublicAppFlowExecution";
    public const string PublicAppStepExecution = "PublicAppStepExecution";
    public const string ActionWebhookCall = "ActionWebhookCall";
    public const string PublicMarketplaceAppLaunch = "PublicMarketplaceAppLaunch";
}
