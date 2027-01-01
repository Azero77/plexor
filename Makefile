# ------------------------
# Variables
# ------------------------
m ?= VideoUploading
PROJECT = src/alphazero-api/Modules/$(m)/Infrastructure/Infrastructure.csproj
API = src/alphazero-api/AlphaZero.API/AlphaZero.API.csproj
o = Migrations
ifeq ($(m),Payments)
o = Persistence/Migrations/EF
endif
DbContext = AlphaZero.Modules.$(m).Infrastructure.Persistance.AppDbContext

# ------------------------
# Help
# ------------------------
migrations-help:
	@echo "Makefile commands:"
	@echo "  make migrations-create NAME=MigrationName [m=ModuleName]  # Create an EF migration for an existing module"
	@echo "  make migrations-migrate [m=ModuleName]                   # Apply module migrations"
	@echo "  make migrations-payments                                  # Apply Payments SQL baseline and EF migrations"
	@echo "  make migrations-clean [-m=ModuleName]                     # Remove last EF migration"

# ------------------------
# Create migration
# ------------------------
migrations-create:
ifndef NAME
	$(error "NAME variable is required. Usage: make migrations-create NAME=MigrationName [m=ModuleName]")
endif
	dotnet ef migrations add $(NAME) --project $(PROJECT) --startup-project $(API) --output-dir $(o) --context $(DbContext)

migrations-sql-generate-migration:

ifndef NAME
	$(error "NAME variable is required. Usage: make migrations-create NAME=MigrationName [m=ModuleName]")
endif
	dotnet ef migrations script -o src/alphazero-api/Modules/$(m)/Infrastructure/Persistence/Migrations/$(NAME).sql --project $(PROJECT) --startup-project $(API) --context $(DbContext)


# ------------------------
# Apply migrations
# ------------------------
migrations-migrate:
ifeq ($(m),Payments)
	dotnet run --project $(API) -- --apply-payments-migrations
else
	dotnet ef database update --project $(PROJECT) --startup-project $(API) --context $(DbContext)
endif

# ------------------------
# Remove last migration
# ------------------------
migrations-clean:
	dotnet ef migrations remove --project $(PROJECT) --startup-project $(API) --force --context $(DbContext)

# Payments applies its SQL baseline first, then EF Core migrations through the same runner used by module startup.
migrations-payments:
	dotnet run --project $(API) -- --apply-payments-migrations

# Deployment invocation: set PAYMENTS_MIGRATION_CONNECTION_STRING to a role-creating migration principal.
deploy-migrations-payments:
	@test -n "$$PAYMENTS_MIGRATION_CONNECTION_STRING" || (echo 'PAYMENTS_MIGRATION_CONNECTION_STRING must be set' >&2; exit 1)
	PAYMENTS__MIGRATIONCONNECTIONSTRING="$$PAYMENTS_MIGRATION_CONNECTION_STRING" dotnet run --project $(API) -c Release -- --apply-payments-migrations


#-------------------------
# Run Aspire
#-------------------------

run:
	dotnet run --project src/alphazero-api/aspire/AlphaZero.AppHost/AlphaZero.AppHost.csproj

#-------------------------
# Deploy CDK Infrastructure
#-------------------------
cdk-deploy:
	cdk deploy --all --app "dotnet run -p infrastructure/AlphaZero.Cdk/AlphaZero.Cdk.csproj"

#-------------------------
# Payments Tests (matches .github/workflows/payments-stripe-*.yml)
#-------------------------
.PHONY: test-payments-unit test-payments-integration test-payments-stripe-smoke

test-payments-unit:
	dotnet test tests/Modules/Payments/Payments.UnitTests/Payments.UnitTests.csproj --configuration Release --verbosity normal

test-payments-integration:
	dotnet test tests/Modules/Payments/Payments.Tests.Integration/Payments.Tests.Integration.csproj --configuration Release --filter "FullyQualifiedName!~StripeTestSmokeTests" --verbosity normal

test-payments-stripe-smoke:
	dotnet test tests/Modules/Payments/Payments.Tests.Integration/Payments.Tests.Integration.csproj --configuration Release --filter "FullyQualifiedName~StripeTestSmokeTests" --verbosity normal

#-------------------------
# Module Tests (compact sequential runner; use MODULE=Name to filter)
#-------------------------
.PHONY: test-modules test-modules-build test-unit test-integration

test-modules:
	./scripts/run-tests.sh $(if $(MODULE),--module $(MODULE))

test-modules-build:
	./scripts/run-tests.sh --build $(if $(MODULE),--module $(MODULE))

test-unit:
	./scripts/run-tests.sh --unit $(if $(MODULE),--module $(MODULE))

test-integration:
	./scripts/run-tests.sh --integration $(if $(MODULE),--module $(MODULE))