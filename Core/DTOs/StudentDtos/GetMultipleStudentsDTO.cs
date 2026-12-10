namespace MIO.Core.DTOs.StudentDtos;

public class GetMultipleStudentsDTO
{
    public IEnumerable<int> Ids { get; set; } = [];
}