using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Infrastructure;
using AlphaZero.Shared.Infrastructure.Messaging;
using AlphaZero.Shared.Presentation.Middlewares;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Migrations;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using FastEndpoints;
using FastEndpoints.Swagger;
using MassTransit;
using MassTransit.EntityFrameworkCoreIntegration;
using Microsoft.EntityFrameworkCore;
using NSwag;
using NSwag.AspNetCore;
using System.Reflection;
using System.Security.Claims;

namespace AlphaZero.API;

public class Program
{
    public static async Task Main(string[] args)
    {
        if (args.Contains("--apply-payments-migrations", StringComparer.Ordinal))
        {
            var migrationBuilder = WebApplication.CreateBuilder(args.Where(argument => argument != "--apply-payments-migrations").ToArray());
            await PaymentsSqlMigrationRunner.ApplyConfiguredAsync(
                migrationBuilder.Configuration,
                allowRuntimeConnectionFallback: false);
            return;
        }

        var builder = CreateWebApplicationBuilder(args);
        var app = builder.Build();

        // Initialize and Run
        var moduleInstances = app.Services.GetServices<IModule>().ToList();
        var moduleTypes = moduleInstances.Select(m => m.GetType()).ToList();

        InitializeModules(app, moduleInstances);
        
        app.UseExceptionHandler();
        
        if (app.Environment.IsDevelopment())
        {
            app.UseCors(b => b.AllowAnyHeader().SetIsOriginAllowed(_ => true).AllowAnyMethod().AllowCredentials());
        }
        //app.UseHttpsRedirection();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapDefaultEndpoints();
        app.UseFastEndpoints(c =>
        {
            c.Errors.UseProblemDetails();
            c.Serializer.Options.Converters.Add(new AlphaZero.Modules.Identity.Infrastructure.Serialization.ResourcePatternJsonConverter());
            c.Serializer.Options.Converters.Add(new AlphaZero.Modules.Identity.Infrastructure.Serialization.ResourceArnJsonConverter());
            c.Serializer.Options.Converters.Add(new AlphaZero.Modules.Identity.Infrastructure.Serialization.ConditionNodeJsonConverter());
            c.Endpoints.Configurator = ep =>
            {
                if (builder.Configuration.GetValue<bool>("Testing:BypassIAM"))
                {
                    ep.PreProcessor<IAMDevPreprocessor>(Order.Before);
                }
                else
                {
                    ep.PreProcessor<IAMPreprocessor>(Order.Before);
                }
                // Intentionally registered after IAMPreprocessor/IAMDevPreprocessor with the same
                // Order.Before so lifecycle enforcement executes immediately after IAM auth checks.
                ep.PreProcessor<TenantLifecyclePreprocessor>(Order.Before);
            };
        });
        if (app.Environment.IsDevelopment())
        {
            app.UseSwaggerGen(uiConfig: c =>
            {
                c.OAuth2Client = new OAuth2ClientSettings()
                {
                    ClientId = builder.Configuration["Authentication:ClientId"],
                    UsePkceWithAuthorizationCodeGrant = true,
                };
            }); 
        }
        MapModulesEndpoint(app, moduleTypes);


        // Run migrations only when NOT in design-time (EF tools)
        // EF tools don't call Main if they find CreateBuilder, but we ensure safety here too.
        await app.RunMigrations(moduleInstances);
        var identityModule = moduleInstances.OfType<AlphaZero.Modules.Identity.Presentation.IdentityModule>().FirstOrDefault();
        if (identityModule is not null)
        {
            using var scope = identityModule.CreateScope();
            var identityContext = scope.Resolve<AlphaZero.Modules.Identity.Infrastructure.Persistance.AppDbContext>();
            var bootstrapOperator = AlphaZero.Modules.Identity.Infrastructure.Persistance.Seeding.PlatformOperatorBootstrapOptions.FromConfiguration(app.Configuration);
            var passwordHasher = scope.Resolve<AlphaZero.Shared.Domain.IPasswordHasher>();
            await AlphaZero.Modules.Identity.Infrastructure.Persistance.Seeding.IdentitySeedReader.SeedAsync(
                identityContext,
                includeDevUsers: app.Environment.IsDevelopment(),
                bootstrapOperator: bootstrapOperator,
                passwordHasher: passwordHasher);
        }

        if (app.Environment.IsDevelopment())
        {
            var tenantsModule = moduleInstances.OfType<AlphaZero.Modules.Tenants.Presentation.TenantsModule>().FirstOrDefault();
            if (tenantsModule is not null)
            {
                using var scope = tenantsModule.CreateScope();
                var tenantsContext = scope.Resolve<AlphaZero.Modules.Tenants.Infrastructure.Persistance.AppDbContext>();
                await AlphaZero.Modules.Tenants.Infrastructure.Persistance.Seeding.TenantSeeder.SeedAsync(tenantsContext);
            }
        }

        app.MapGet("users/me", (ClaimsPrincipal principal) =>
        {
            return principal.Claims.ToDictionary(c => c.Type, c => c.Value);
        }).RequireAuthorization();

        await app.RunAsync();
    }

    public static WebApplicationBuilder CreateWebApplicationBuilder(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        
        LoadModuleAssemblies();

        builder.AddServiceDefaults();
        builder.Services.AddAuthentication(options =>
        {
            options.DefaultAuthenticateScheme = Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme;
        })
        .AddJwtBearer(options =>
        {
            options.MapInboundClaims = false;
            options.Authority = builder.Configuration["Authentication:Authority"];
            options.Audience = builder.Configuration["Authentication:Audience"];
            options.RequireHttpsMetadata = false;
            
            var internalSecret = builder.Configuration["Jwt:Secret"] ?? string.Empty;
            var internalIssuer = builder.Configuration["Authentication:InternalIssuer"];
            var internalAudience = builder.Configuration["Authentication:InternalAudience"];
            var idpIssuer = builder.Configuration["Authentication:Authority"] ;
            var idpAudience = builder.Configuration["Authentication:Audience"];

            options.TokenValidationParameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuers = new[] { idpIssuer, internalIssuer },
                ValidateAudience = true,
                ValidAudiences = new[] { idpAudience, internalAudience },
                IssuerSigningKey = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(internalSecret)),
                // Keycloak keys will still be fetched via the Authority endpoint and added automatically.
            };
        });
        
        builder.Services.AddAuthorization();
        
        builder.Services.AddSharedInfrastructure(builder.Configuration, builder.Environment); 
        builder.Services.AddDatabaseSettings(builder.Configuration);
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddCors();
        builder.Services.AddFastEndpoints(o =>
        {
            o.SourceGeneratorDiscoveredTypes = new List<Type>(); // Disable SG to allow manual assembly scanning
            o.Assemblies = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => a.FullName!.StartsWith("AlphaZero"))
                .ToList();
        }).SwaggerDocument( o =>
        {
            o.ShortSchemaNames = true;
            o.DocumentSettings = s =>
            {
                s.Title = "Alpha Zero";
                
                
                s.AddAuth("oauth2", new()
                {
                    Type = OpenApiSecuritySchemeType.OAuth2,
                    Flows = new()
                    {
                        AuthorizationCode = new()
                        {
                            AuthorizationUrl = builder.Configuration["Authentication:AuthorizationUrl"]!,
                            TokenUrl = builder.Configuration["Authentication:TokenUrl"]!,
                            Scopes = new Dictionary<string, string>
                            {
                                ["openid"] = "openid",
                                ["profile"] = "profile",
                                ["email"] = "email"
                            }
                        }
                    },
                    
                });
            };
        });

        var moduleInstances = RegisterModules(builder);

        ConfigureMassTransit(builder, moduleInstances);
        ConfigureAutofac(builder, moduleInstances);

        return builder;
    }

    private static void LoadModuleAssemblies()
    {
        string[] assembliesPath = Directory.GetFiles(AppDomain.CurrentDomain.BaseDirectory, "*.dll");
        foreach (var path in assembliesPath)
        {
            var assemblyName = AssemblyName.GetAssemblyName(path);
            if (assemblyName.FullName.StartsWith("AlphaZero"))
            {
                Assembly.Load(assemblyName);
            }
        }
    }

    private static List<IModule> RegisterModules(WebApplicationBuilder builder)
    {
        var moduleTypes = AppDomain.CurrentDomain.GetAssemblies()
            .SelectMany(c => c.GetTypes().Where(t => t.IsClass && !t.IsAbstract && typeof(AppModule).IsAssignableFrom(t)))
            .ToList();

        List<IModule> moduleInstances = new();
        foreach (var type in moduleTypes)
        {
            var instance = (IModule)Activator.CreateInstance(type)!;
            instance.Configuration = builder.Configuration;
            instance.RegisterGlobal(builder.Services);
            moduleInstances.Add(instance);
        }
        return moduleInstances;
    }

    private static void ConfigureMassTransit(WebApplicationBuilder builder, List<IModule> moduleInstances)
    {
        var assemblies = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => a.FullName!.StartsWith("AlphaZero"))
            .ToArray();

        builder.Services.AddDbContext<JobServiceSagaDbContext>((sp, opts) =>
        {
            DatabaseSettings dbSettings = DatabaseSettings.GetDatabaseSettings(builder.Configuration);

            opts.UseNpgsql(dbSettings.ConnectionString, h =>
            {
                h.MigrationsAssembly(typeof(DatabaseSettings).Assembly.FullName);//shared assembly name
                h.MigrationsHistoryTable("__JobServiceSagaMigrationHistory", "Jobs");
            });
        });

        builder.Services.AddMassTransit(x =>
        {
            x.SetKebabCaseEndpointNameFormatter();
            x.AddJobSagaStateMachines(options =>
            {
                options.FinalizeCompleted = true;


            }).EntityFrameworkRepository(r =>
            {
                r.ConcurrencyMode = ConcurrencyMode.Pessimistic;
                r.ExistingDbContext<JobServiceSagaDbContext>();
                r.UsePostgres();
            });
            x.AddConsumers(filter => !filter.Name.Contains("sqs", StringComparison.InvariantCultureIgnoreCase), assemblies);
            foreach (var module in moduleInstances)
            {
                module.ConfigureModuleBus(x);
            }
            x.AddDelayedMessageScheduler();
            x.UsingInMemory((context, cfg) =>
            {
                var hostSettings = context.GetService<MassTransitHostSettings>();
                var baseUri = hostSettings?.BaseAddress ?? context.GetService<IConfiguration>()?["MassTransit:BaseAddress"];
                if (!string.IsNullOrEmpty(baseUri))
                {
                    cfg.Host(new Uri(baseUri));
                }
                cfg.UseDelayedMessageScheduler();
                cfg.UseConsumeFilter(typeof(TenantConsumeFilter<>), context);
                cfg.UsePublishFilter(typeof(TenantPublishFilter<>), context);
                cfg.UseSendFilter(typeof(TenantSendFilter<>), context);
                cfg.ConfigureEndpoints(context);
            });


            x.ConfigureHealthCheckOptions(options =>
            {
                options.Name = "module-bus";
            });
        });

        builder.Services.AddMassTransit<IExternalBus>(x =>
        {
            x.AddEntityFrameworkOutbox<AlphaZero.Modules.VideoUploading.Infrastructure.Persistance.AppDbContext>(o =>
            {
                o.UsePostgres(false);
                o.UseBusOutbox(c => c.DisableDeliveryService());
                o.QueryDelay = TimeSpan.FromMinutes(5);
                o.DuplicateDetectionWindow = TimeSpan.FromMinutes(30);
            });


            x.AddConsumers(filter => filter.Name.Contains("sqs", StringComparison.InvariantCultureIgnoreCase), assemblies);
            
            var region = builder.Configuration.GetAWSOptions().Region?.SystemName
                ?? Environment.GetEnvironmentVariable("AWS_REGION")
                ?? "eu-north-1";
            var serviceUrl = builder.Configuration["AWS:ServiceURL"]
                ?? Environment.GetEnvironmentVariable("AWS_ENDPOINT_URL");
            
            x.UsingAmazonSqs((context, cfg) =>
            {
                var hostRegion = region;
                cfg.Host(hostRegion, h =>
                {
                    if (!string.IsNullOrWhiteSpace(serviceUrl))
                    {
                        h.Config(new Amazon.SQS.AmazonSQSConfig
                        {
                            ServiceURL = serviceUrl,
                            AuthenticationRegion = hostRegion
                        });
                        h.Config(new Amazon.SimpleNotificationService.AmazonSimpleNotificationServiceConfig
                        {
                            ServiceURL = serviceUrl,
                            AuthenticationRegion = hostRegion
                        });
                    }
                });
                cfg.UseConsumeFilter(typeof(TenantConsumeFilter<>), context);
                cfg.UsePublishFilter(typeof(TenantPublishFilter<>), context);
                cfg.UseSendFilter(typeof(TenantSendFilter<>), context);
                cfg.ConfigureEndpoints(context);
            });

            x.ConfigureHealthCheckOptions(options =>
            {
                options.Name = "external-bus";
            });
        });
        
        builder.Services.AddMassTransitMultiBusOutboxWorkaround<IExternalBus, AlphaZero.Modules.VideoUploading.Infrastructure.Persistance.AppDbContext>();
    }

    private static void ConfigureAutofac(WebApplicationBuilder builder, List<IModule> moduleInstances)
    {
        // Replace MassTransit's buggy BusOutboxNotification with a thread-safe one
        builder.Services.AddSingleton<MassTransit.Middleware.Outbox.IBusOutboxNotification, AlphaZero.Shared.Infrastructure.ThreadSafeBusOutboxNotification>();

        builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());
        builder.Host.ConfigureContainer<ContainerBuilder>(containerBuilder =>
        {
            foreach (var moduleInstance in moduleInstances)
            {
                containerBuilder.RegisterModule((Autofac.Module)moduleInstance);
                containerBuilder.RegisterInstance(moduleInstance).AsSelf().As<IModule>().SingleInstance();
            }
        });
    }

    private static void MapModulesEndpoint(IEndpointRouteBuilder app, List<Type> modules)
    {
        foreach (var module in modules)
        {
            var endpointTypes = module.Assembly
                .GetTypes()
                .Where(t => !t.IsAbstract && t.IsClass && typeof(Shared.IEndpoint).IsAssignableFrom(t))
                .ToList();

            var endpoints = endpointTypes.Select(s => (Shared.IEndpoint)Activator.CreateInstance(s)!);
            foreach (var endpoint in endpoints)
            {
                endpoint.MapEndpoint(app);
            }
        }
    }

    private static void InitializeModules(WebApplication app, IEnumerable<IModule> modules)
    {
        var root = app.Services.GetAutofacRoot();
        foreach (var module in modules)
        {
            module.Initialize(root);
        }
    }
}
