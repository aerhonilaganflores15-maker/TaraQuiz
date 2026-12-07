using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaraQuiz.Migrations
{
    /// <inheritdoc />
    public partial class GuestQuizSupport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsGuestAccount",
                table: "AspNetUsers",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsGuestAccount",
                table: "AspNetUsers");
        }
    }
}
