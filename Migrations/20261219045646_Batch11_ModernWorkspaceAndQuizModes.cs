using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TaraQuiz.Migrations
{
    /// <inheritdoc />
    public partial class Batch11_ModernWorkspaceAndQuizModes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Color",
                table: "Topics",
                type: "varchar(20)",
                maxLength: 20,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<int>(
                name: "ParentTopicId",
                table: "Topics",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SortOrder",
                table: "Topics",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "HighlightsJson",
                table: "StudyReviewers",
                type: "longtext",
                nullable: false)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "ImageOcclusionsJson",
                table: "StudyReviewers",
                type: "longtext",
                nullable: false)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<int>(
                name: "SourceDocumentId",
                table: "StudyReviewers",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TutorNotesJson",
                table: "StudyReviewers",
                type: "longtext",
                nullable: false)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<int>(
                name: "SortOrder",
                table: "QuestionSets",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "SourceDocumentId",
                table: "QuestionSets",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MetadataJson",
                table: "Questions",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "PreBakedExplanationJson",
                table: "Questions",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<int>(
                name: "SourcePageNumber",
                table: "Questions",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourcePagesJson",
                table: "Documents",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "StoredSourcePath",
                table: "Documents",
                type: "varchar(500)",
                maxLength: 500,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<int>(
                name: "DailyGoalMinutes",
                table: "AspNetUsers",
                type: "int",
                nullable: false,
                defaultValue: 15);

            migrationBuilder.AddColumn<string>(
                name: "ThemePreference",
                table: "AspNetUsers",
                type: "varchar(12)",
                maxLength: 12,
                nullable: false,
                defaultValue: "system")
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_Topics_SubjectId_SortOrder",
                table: "Topics",
                columns: new[] { "SubjectId", "SortOrder" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Topics_SubjectId_SortOrder",
                table: "Topics");

            migrationBuilder.DropColumn(
                name: "Color",
                table: "Topics");

            migrationBuilder.DropColumn(
                name: "ParentTopicId",
                table: "Topics");

            migrationBuilder.DropColumn(
                name: "SortOrder",
                table: "Topics");

            migrationBuilder.DropColumn(
                name: "HighlightsJson",
                table: "StudyReviewers");

            migrationBuilder.DropColumn(
                name: "ImageOcclusionsJson",
                table: "StudyReviewers");

            migrationBuilder.DropColumn(
                name: "SourceDocumentId",
                table: "StudyReviewers");

            migrationBuilder.DropColumn(
                name: "TutorNotesJson",
                table: "StudyReviewers");

            migrationBuilder.DropColumn(
                name: "SortOrder",
                table: "QuestionSets");

            migrationBuilder.DropColumn(
                name: "SourceDocumentId",
                table: "QuestionSets");

            migrationBuilder.DropColumn(
                name: "MetadataJson",
                table: "Questions");

            migrationBuilder.DropColumn(
                name: "PreBakedExplanationJson",
                table: "Questions");

            migrationBuilder.DropColumn(
                name: "SourcePageNumber",
                table: "Questions");

            migrationBuilder.DropColumn(
                name: "SourcePagesJson",
                table: "Documents");

            migrationBuilder.DropColumn(
                name: "StoredSourcePath",
                table: "Documents");

            migrationBuilder.DropColumn(
                name: "DailyGoalMinutes",
                table: "AspNetUsers");

            migrationBuilder.DropColumn(
                name: "ThemePreference",
                table: "AspNetUsers");
        }
    }
}
