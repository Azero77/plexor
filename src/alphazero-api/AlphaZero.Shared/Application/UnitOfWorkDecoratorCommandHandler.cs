using ErrorOr;
using MediatR;

namespace AlphaZero.Shared.Application;

public class UnitOfWorkDecoratorCommandHandler<TRequest, TResponse> : IPipelineBehavior<TRequest, ErrorOr<TResponse>>
    where TRequest : IRequest<ErrorOr<TResponse>>
{
    private readonly IUnitOfWork _unitOfWork;

    public UnitOfWorkDecoratorCommandHandler(IUnitOfWork unitOfWork)
    {
        _unitOfWork = unitOfWork;
    }


    public async Task<ErrorOr<TResponse>> Handle(TRequest request, RequestHandlerDelegate<ErrorOr<TResponse>> next, CancellationToken cancellationToken)
    {
        var result = await next(cancellationToken);

        if (request is not ICommand<TResponse>)
        {
            return result;
        }
        if (!result.IsError)
        {
            var saveResult = await _unitOfWork.SaveChangesOrErrorAsync(cancellationToken);
            if (saveResult.IsError)
            {
                return saveResult.Errors;
            }
        }

        return result;
    }
}


public interface ICommand<TResponse> : IRequest<ErrorOr<TResponse>> { }
