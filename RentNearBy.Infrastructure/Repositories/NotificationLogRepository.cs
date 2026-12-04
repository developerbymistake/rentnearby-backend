using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Interfaces;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Repositories;

public class NotificationLogRepository(ApplicationDbContext context) : INotificationLogRepository
{
    public async Task AddAsync(NotificationLog log)
        => await context.NotificationLogs.AddAsync(log);
}
