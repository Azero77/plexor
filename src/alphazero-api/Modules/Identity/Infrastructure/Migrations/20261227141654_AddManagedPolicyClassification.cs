using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlphaZero.Modules.Identity.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddManagedPolicyClassification : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Classification",
                schema: "Identity",
                table: "ManagedPolicies",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "TenantAssignable");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Classification",
                schema: "Identity",
                table: "ManagedPolicies");
        }
    }
}
