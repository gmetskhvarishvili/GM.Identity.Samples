using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GM.Identity.Sample.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddUserHasPassword : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "has_password",
                schema: "identity",
                table: "users",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            // Accounts Google, Facebook or Apple made already hold a password nobody knows. Only those are
            // created by their own user with the email confirmed in the same moment.
            migrationBuilder.Sql("""
                UPDATE identity.users
                SET has_password = false
                WHERE created_by = id
                  AND email_confirmed_at BETWEEN created_at - interval '1 second' AND created_at + interval '1 second';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "has_password",
                schema: "identity",
                table: "users");
        }
    }
}
