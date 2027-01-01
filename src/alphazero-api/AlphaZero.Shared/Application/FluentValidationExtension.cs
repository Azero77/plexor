using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using FluentValidation;

namespace AlphaZero.Shared.Application;

public static class FluentValidationExtension
{
    public static IRuleBuilderOptions<TRequest, string?> IsValidUrl<TRequest>(this IRuleBuilder<TRequest, string?> ruleBuilder)
    {
        // TODO
        //here after we set our s3 url , it should points to it , 
        return ruleBuilder
            .Must(url => string.IsNullOrWhiteSpace(url) || (Uri.TryCreate(url, UriKind.Absolute, out var outUri) && (outUri.Scheme == Uri.UriSchemeHttp || outUri.Scheme == Uri.UriSchemeHttps)))
            .WithMessage("{PropertyName} must be a valid absolute http or https URL.");
    }

    public static IRuleBuilderOptions<TRequest, string?> ValidTargetResourceArn<TRequest>(this IRuleBuilder<TRequest, string?> ruleBuilder)
    {
        return ruleBuilder
            .Must(raw =>
                string.IsNullOrWhiteSpace(raw)
                || (ResourceArn.TryParse(raw.Trim(), out var arn)
                    && ContextualAuthorizationHelper.TryValidateContainerHint(arn, out _)))
            .WithErrorCode(ContextualAuthorizationConstants.InvalidTargetContainerErrorCode)
            .WithMessage("TargetResourceArn must be a valid container resource ARN.");
    }
}