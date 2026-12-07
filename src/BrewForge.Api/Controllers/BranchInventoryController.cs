using BrewForge.Api.Auth;
using BrewForge.Application.Inventory;
using BrewForge.Domain.Identity;
using BrewForge.Domain.Inventory;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
namespace BrewForge.Api.Controllers;
[ApiController]
[Route("api/v1/branch-inventory")]
public sealed class BranchInventoryController(BranchInventoryService inventory) : ControllerBase
{
    [HttpGet, AuthorizeRoles(RoleName.BranchManager, RoleName.Admin, RoleName.RdManager, RoleName.TrainingManager)]
    public Task<InventoryView> Read([FromQuery] long? branchId, CancellationToken ct) => inventory.ReadAsync(branchId, ct);
    [HttpPost("lots"), Authorize(Policy = Policies.BranchManager)]
    public Task<long> Receive(LotReceiptRequest request, CancellationToken ct) => inventory.ReceiveAsync(request, ct);
    [HttpPost("lots/{id:long}/replenish"), Authorize(Policy = Policies.BranchManager)]
    public Task<long> Replenish(long id, LotMoveRequest request, CancellationToken ct) => inventory.MoveAsync(id, request, "REPLENISH", ct);
    [HttpPost("lots/{id:long}/waste"), Authorize(Policy = Policies.BranchManager)]
    public Task<long> Waste(long id, LotMoveRequest request, CancellationToken ct) => inventory.MoveAsync(id, request, "WASTE", ct);
    [HttpPost("lots/{id:long}/reconcile"), Authorize(Policy = Policies.BranchManager)]
    public Task<long> Reconcile(long id, LotReconcileRequest request, CancellationToken ct) => inventory.ReconcileAsync(id, request, ct);
    [HttpPost("assets/{id:long}/transfer"), Authorize(Policy = Policies.BranchManager)]
    public Task<long> TransferAsset(long id, AssetTransferRequest request, CancellationToken ct) => inventory.TransferAssetAsync(id, request, ct);
    [HttpPost("lots/{id:long}/count"), Authorize(Policy = Policies.BranchManager)]
    public Task<long> Count(long id, LotMoveRequest request, CancellationToken ct) => inventory.CountLotAsync(id, request, ct);
    [HttpPost("lots/{id:long}/transfer"), Authorize(Policy = Policies.BranchManager)]
    public Task<long> Transfer(long id, TransferRequest request, CancellationToken ct) => inventory.TransferAsync(id, request, ct);
    [HttpPost("transfers/{id:long}/receive"), Authorize(Policy = Policies.BranchManager)]
    public Task<long> ReceiveTransfer(long id, TransferReceiveRequest request, CancellationToken ct) => inventory.ReceiveTransferAsync(id, request, ct);
    [HttpPost("assets"), Authorize(Policy = Policies.BranchManager)]
    public Task<BranchAsset> Asset(AssetRequest request, CancellationToken ct) => inventory.AddAssetAsync(request, ct);
    [HttpPut("assets/{id:long}/status"), Authorize(Policy = Policies.BranchManager)]
    public Task<BranchAsset> AssetState(long id, AssetStateRequest request, CancellationToken ct) => inventory.AssetStateAsync(id, request, ct);
    [HttpPut("holds"), Authorize(Policy = Policies.BranchManager)]
    public Task<ServiceHold> Hold(HoldRequest request, CancellationToken ct) => inventory.HoldAsync(request, ct);
}
